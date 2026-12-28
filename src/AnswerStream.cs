using System.Runtime.CompilerServices;
using System.Text;
using System.Threading.Channels;

namespace OfflineAnswer;

internal static class AnswerStream
{
	// A single bounded producer for both providers. Disposing the reader must also
	// unblock an outstanding HTTP read or a write waiting on a full channel.
	internal static async IAsyncEnumerable<AnswerChunk> Run(
		Func<Func<AnswerChunk, ValueTask>, CancellationToken, Task> produce,
		[EnumeratorCancellation] CancellationToken cancellation)
	{
		using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
		var token = lifetime.Token;
		var channel = Channel.CreateBounded<AnswerChunk>(new BoundedChannelOptions(64)
		{
			SingleReader = true,
			SingleWriter = true,
			FullMode = BoundedChannelFullMode.Wait
		});
		var producer = Task.Run(async () =>
		{
			try
			{
				await produce(chunk => channel.Writer.WriteAsync(chunk, token), token).ConfigureAwait(false);
				channel.Writer.TryComplete();
			}
			catch (Exception ex) { channel.Writer.TryComplete(ex); }
		});
		try
		{
			// Cancellation stops the writer. Drain already accepted chunks before reporting its error.
			await foreach (var chunk in channel.Reader.ReadAllAsync().ConfigureAwait(false))
				yield return chunk;
			token.ThrowIfCancellationRequested();
		}
		finally
		{
			lifetime.Cancel();
			await producer.ConfigureAwait(false);
		}
	}

	internal static async Task<string> CollectAsync(IAsyncEnumerable<AnswerChunk> stream, CancellationToken token)
	{
		var text = new StringBuilder();
		await foreach (var chunk in stream.WithCancellation(token).ConfigureAwait(false))
		{
			if (chunk.ReplaceText != null) text.Clear().Append(chunk.ReplaceText);
			else text.Append(chunk.Delta);
		}
		return text.ToString();
	}
}
