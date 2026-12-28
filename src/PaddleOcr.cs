using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using SkiaSharp;
using System.Text;

namespace OfflineAnswer;

internal static class PaddleOcr
{
    private static readonly SemaphoreSlim Gate = new(1);
    private static readonly Lazy<Models> Sessions = new(() => new Models());
    private sealed class Models
    {
        internal readonly InferenceSession Detector, Reader;
        internal readonly string[] Characters;
        internal Models()
        {
            string dir = Path.Combine(AppContext.BaseDirectory, "ocr");
            Characters = ["", .. File.ReadAllLines(Path.Combine(dir, "characters.txt")), " "];
            using var config = new SessionOptions { IntraOpNumThreads = Math.Min(4, Environment.ProcessorCount), InterOpNumThreads = 1 };
            config.AddSessionConfigEntry("session.intra_op.allow_spinning", "0");
            Detector = new(Path.Combine(dir, "det.onnx"), config);
            try { Reader = new(Path.Combine(dir, "rec.onnx"), config); }
            catch { Detector.Dispose(); throw; }
        }
    }

    internal static async Task<string> ReadAsync(ReadOnlyMemory<byte> bytes, CancellationToken token)
    {
        await Gate.WaitAsync(token).ConfigureAwait(false);
        try { return await Task.Run(() => Read(bytes, token), token).ConfigureAwait(false); }
        finally { Gate.Release(); }
    }

    internal static async Task<string> WithFallbackAsync(ReadOnlyMemory<byte> bytes, CancellationToken token)
    {
        try { return await ReadAsync(bytes, token).ConfigureAwait(false); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or OnnxRuntimeException or TypeInitializationException or DllNotFoundException or BadImageFormatException or EntryPointNotFoundException)
        {
            token.ThrowIfCancellationRequested();
            return await WindowsOcr.RecognizeImageAsync(bytes, token).ConfigureAwait(false);
        }
    }

    private static unsafe DenseTensor<float> Input(SKBitmap image, SKRectI box, int width, int height, bool detect)
    {
        using var scaled = new SKBitmap(width, height, SKColorType.Bgra8888, SKAlphaType.Opaque);
        using var canvas = new SKCanvas(scaled);
        using var paint = new SKPaint { FilterQuality = SKFilterQuality.Medium };
        canvas.Clear(SKColors.White);
        canvas.DrawBitmap(image, box, new SKRect(0, 0, width, height), paint);
        var data = new float[3 * width * height];
        ReadOnlySpan<float> mean = detect ? [0.485f, 0.456f, 0.406f] : [0.5f, 0.5f, 0.5f];
        ReadOnlySpan<float> std = detect ? [0.229f, 0.224f, 0.225f] : [0.5f, 0.5f, 0.5f];
        byte* pixel = (byte*)scaled.GetPixels();
        for (int c = 0; c < 3; c++)
            for (int i = 0; i < width * height; i++)
                data[c * width * height + i] = (pixel[4 * i + c] / 255f - mean[c]) / std[c];
        return new(data, [1, 3, height, width]);
    }

    private static string Read(ReadOnlyMemory<byte> bytes, CancellationToken token)
    {
        if (bytes.IsEmpty || bytes.Length > AnswerWorkflow.MaxImageBytes) return "";
        using var encoded = SKData.CreateCopy(bytes.Span);
        using var codec = SKCodec.Create(encoded);
        if (codec == null || (long)codec.Info.Width * codec.Info.Height > 8_000_000) return "";
        if (Math.Max(codec.Info.Width, codec.Info.Height) > 16384) return "";
        using var image = SKBitmap.Decode(codec);
        if (image == null) return "";
        var model = Sessions.Value;
        token.ThrowIfCancellationRequested();
        using var options = new RunOptions();
        using var stop = token.Register(() => options.Terminate = true);
        double scale = Math.Min(1, 1536d / Math.Max(image.Width, image.Height));
        int Dim(int n) => Math.Max(32, (int)Math.Round(n * scale / 32) * 32);
        int w = Dim(image.Width), h = Dim(image.Height);
        var input = Input(image, new(0, 0, image.Width, image.Height), w, h, true);
        using var detections = model.Detector.Run([NamedOnnxValue.CreateFromTensor(model.Detector.InputNames[0], input)], model.Detector.OutputNames, options);
        var map = detections.First().AsTensor<float>();
        var output = new List<string>();
        foreach (var box in Boxes(map, image.Width, image.Height).OrderBy(b => b.MidY).ThenBy(b => b.Left))
        {
            token.ThrowIfCancellationRequested();
            int width = Math.Max(16, (int)Math.Ceiling(box.Width * 48d / box.Height));
            if (width > 4800) return "";
            var crop = Input(image, box, width, 48, false);
            using var pred = model.Reader.Run([NamedOnnxValue.CreateFromTensor(model.Reader.InputNames[0], crop)], model.Reader.OutputNames, options);
            var probs = pred.First().AsTensor<float>();
            int classes = probs.Dimensions[2], previous = -1;
            if (classes != model.Characters.Length) throw new InvalidDataException($"OCR alphabet {classes}/{model.Characters.Length}");
            var scores = ((DenseTensor<float>)probs).Buffer.Span;
            var line = new StringBuilder();
            for (int t = 0; t < probs.Dimensions[1]; t++)
            {
                var row = scores.Slice(t * classes, classes);
                int best = 0;
                for (int j = 1; j < row.Length; j++) if (row[j] > row[best]) best = j;
                if (best != 0 && best != previous)
                {
                    string character = model.Characters[best];
                    bool critical = character.Any(c => char.IsNumber(c) || "不非无未最多大小低高少允许禁止+-−=<>≤≥≠/%".Contains(c));
                    line.Append(critical && row[best] < 0.60f ? "�" : character);
                }
                previous = best;
            }
            if (line.Length > 0) output.Add(line.ToString());
        }
        return string.Join('\n', output);
    }

    // Connected text regions in the DB probability map. Expand the shrunken
    // rectangles before recognition of upright desktop text.
    private static List<SKRectI> Boxes(Tensor<float> map, int width, int height)
    {
        int w = map.Dimensions[^1], h = map.Dimensions[^2];
        var pixels = ((DenseTensor<float>)map).Buffer.Span;
        var ink = new bool[w * h];
        for (int i = 0; i < ink.Length; i++) ink[i] = pixels[i] > 0.2f;
        var result = new List<SKRectI>();
        var queue = new int[ink.Length];
        void Add(int k, ref int tail) { if (ink[k]) { ink[k] = false; queue[tail++] = k; } }
        for (int i = 0; i < ink.Length; i++)
        {
            if (!ink[i]) continue;
            int tail = 0; Add(i, ref tail);
            int l = w, r = 0, top = h, bottom = 0; float sum = 0;
            for (int head = 0; head < tail; head++)
            {
                int pos = queue[head], x = pos % w, y = pos / w;
                l = Math.Min(l, x); r = Math.Max(r, x); top = Math.Min(top, y); bottom = Math.Max(bottom, y); sum += pixels[pos];
                if (x > 0) Add(pos - 1, ref tail); if (x + 1 < w) Add(pos + 1, ref tail);
                if (y > 0) Add(pos - w, ref tail); if (y + 1 < h) Add(pos + w, ref tail);
            }
            if (r - l < 2 || bottom - top < 2 || sum / tail < 0.45) continue;
            double pad = 1.4 * (r - l) * (bottom - top) / (2.0 * (r - l + bottom - top));
            var box = new SKRectI(Math.Max(0, (int)((l - pad) * width / w)), Math.Max(0, (int)((top - pad) * height / h)),
                Math.Min(width, (int)Math.Ceiling((r + 1 + pad) * width / w)), Math.Min(height, (int)Math.Ceiling((bottom + 1 + pad) * height / h)));
            if (box.Width > 0 && box.Height > 0) result.Add(box);
        }
        return result;
    }
}
