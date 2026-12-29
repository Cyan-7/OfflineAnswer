using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace OfflineAnswer;

// Local-only detailed records. Never use AppLog.At or a name in the upload rotation.
internal sealed class FieldTestLog : IDisposable
{
	internal const string Folder = "OfflineAnswer-FieldTest";
	internal const string DisableMarker = "disable-private.txt";
	internal static string PrivateDirectory(string launch) => Path.Combine(AppLog.LogRoot(launch), "private");
	internal static readonly string Build = typeof(FieldTestLog).Module.ModuleVersionId.ToString("N");
	private static readonly JsonSerializerOptions Json = new()
	{
		PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
		Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
		Converters = { new JsonStringEnumConverter() }
	};

	// Engine tasks may outlive the request. Release captured content in every execution context.
	private sealed class Scope { internal FieldTestLog? Log; }
	private static readonly AsyncLocal<Scope?> Active = new();
	internal static FieldTestLog? Current => Active.Value?.Log;
	private readonly Scope? previous = Active.Value;
	private readonly List<object> events = [];
	private readonly DateTimeOffset started = DateTimeOffset.Now;
	private readonly string request = AppLog.Request.Value ?? Guid.NewGuid().ToString("N")[..12];
	private readonly string directory;

	private FieldTestLog(string root)
	{
		directory = root;
		Active.Value = new Scope { Log = this };
	}

	internal static FieldTestLog? Begin(string? launchRoot)
	{
		if (string.IsNullOrEmpty(launchRoot)) return null;
		try
		{
			if (File.Exists(Path.Combine(AppLog.LogRoot(launchRoot), DisableMarker))) return null;
			return new FieldTestLog(PrivateDirectory(launchRoot));
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
		{
			AppLog.Failure("field_test_marker_failed", ex);
			return null;
		}
	}

	internal void Add(string kind, object? data)
	{
		lock (events) events.Add(new { utc = DateTimeOffset.UtcNow, kind, data });
	}

	internal JsonElement Snapshot()
	{
		lock (events) return JsonSerializer.SerializeToElement(events, Json);
	}

	internal async Task SaveAsync(Question question, ProviderDescriptor provider, bool rerun, string answer,
		string? copyText, string? referenceSource, ClipboardWrite? delivery, AnswerPhase phase,
		GenerationEndReason? endReason, string? errorType, long elapsedMs)
	{
		try
		{
			// History can be cleared while the file is being written.
			byte[]? image = question.Image.IsEmpty ? null : question.Image.ToArray();
			object[] measurements;
			lock (events) measurements = events.ToArray();
			await Task.Run(() =>
			{
				string day = started.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
				string folder = Path.Combine(directory, day);
				Directory.CreateDirectory(folder);
				string? screenshot = null;
				if (image != null)
				{
					string file = $"{AppLog.Session}-{request}.png";
					try
					{
						File.WriteAllBytes(Path.Combine(folder, file), image);
						screenshot = file;
					}
					catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
					{
						AppLog.Failure("field_test_image_failed", ex);
					}
				}
				using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
				hash.AppendData(Encoding.UTF8.GetBytes(question.Text));
				if (image != null) hash.AppendData(image);
				string line = JsonSerializer.Serialize(new
				{
					schema = "offlineanswer.field-test.v1", started, app = AppVersion.CurrentText,
					build = Build[..12], session = AppLog.Session, request, rerun,
					questionId = Convert.ToHexString(hash.GetHashAndReset()), question = question.Text,
					input = image == null ? "text" : "screenshot", screenshot,
					online = provider.IsOnline, model = provider.ModelName, answer, copyText, referenceSource,
					phase, endReason, errorType, delivery, elapsedMs, events = measurements
				}, Json);
				File.AppendAllText(Path.Combine(folder, "answers.jsonl"), line + "\n", new UTF8Encoding(false));
			}).ConfigureAwait(false);
		}
		catch (Exception ex) when (ex is not OutOfMemoryException)
		{
			// Never send the content or block delivery on a test recorder failure.
			AppLog.Failure("field_test_write_failed", ex);
		}
	}

	public void Dispose()
	{
		if (Active.Value is { } current && current.Log == this)
		{
			current.Log = null;
			Active.Value = previous;
		}
	}
}
