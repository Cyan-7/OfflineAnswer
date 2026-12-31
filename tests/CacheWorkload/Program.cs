using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using OfflineAnswer;
using SkiaSharp;

// Isolated application host. OCR sessions and the library live in this process,
// so their memory is counted once, even while inference is running.
if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("OA_DEVICE_OWNER"))) return 2;
if (args is ["--pressure"])
{
    // Inject availability into the production planner without exhausting the host.
    var integrated = new GpuProbe("Synthetic UMA", 0, 128, 64, false, 6144, Device: "Vulkan0");
    foreach (var spec in ModelCatalog.BuiltIn)
    foreach (int ctx in new[] { 2048, 4096, 8192 })
    foreach (bool image in new[] { false, true })
    {
        long weights = spec.Weights.ExpectedBytes >> 20;
        long projection = image ? (spec.VisionProjector!.ExpectedBytes >> 20) : 0;
        long constrained = weights + projection + 256;
        InferencePlan Plan(long physical, long commit) =>
            HardwareProfile.PlanFor(integrated, true, true, physical, weights, ctx, "auto", projection, commit);
        var normal = Plan(16384, 16384);
        var lowPhysical = Plan(constrained, 16384);
        var lowCommit = Plan(16384, constrained);
        if (!normal.UseGpu || lowPhysical.UseGpu || lowCommit.UseGpu ||
            lowPhysical.PreloadInMemory || lowCommit.PreloadInMemory) return 4;
        Console.WriteLine(JsonSerializer.Serialize(new { weights, ctx, image, constrained,
            normal = normal.Tier.ToString(), physical = lowPhysical.Tier.ToString(), commit = lowCommit.Tier.ToString() }));
    }
    return 0;
}
if (args is ["--image"])
{
    Console.WriteLine(Convert.ToBase64String(Render()));
    return 0;
}
if (args.Length != 1 || !int.TryParse(args[0], out int pid)) return 2;
using var engine = Process.GetProcessById(pid);
if (engine.ProcessName != "llama-server") return 2;
using var app = Process.GetCurrentProcess();
AppLog.OfflineEvaluation = true;
using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(100));
var token = limit.Token;
static byte[] Render()
{
    using var bitmap = new SKBitmap(580, 170);
    using var canvas = new SKCanvas(bitmap);
    using var type = SKTypeface.FromFamilyName("Microsoft YaHei");
    using var font = new SKFont(type, 44);
    using var paint = new SKPaint { Color = SKColors.Black, IsAntialias = true };
    canvas.Clear(SKColors.White);
    canvas.DrawText("TEST  4276", 45, 100, font, paint);
    using var png = bitmap.Encode(SKEncodedImageFormat.Png, 100);
    return png.ToArray();
}
var root = Directory.CreateTempSubdirectory("oa-bench-");
try
{
    var directory = root.CreateSubdirectory("library").FullName;
    using var index = new LibraryIndexService(directory, root.FullName);
    using var model = new LocalModel(root.FullName, new AppSettings { RetrievalEnabled = true }, index);
    var image = Render();
    int reads = 0, builds = 0;
    long jointWorking = 0, jointPrivate = 0, appWorking = 0, engineWorking = 0;
    int samples = 0;
    var clock = Stopwatch.StartNew();
    long baseline = app.WorkingSet64;
    async Task Read()
    {
        var value = await PaddleOcr.ReadAsync(image, token);
        if (!value.Contains("4276", StringComparison.Ordinal)) throw new InvalidDataException("OCR mismatch");
        Interlocked.Increment(ref reads);
    }
    async Task Build()
    {
        for (int i = 0; i < 12; i++)
        {
            var lines = Enumerable.Range(0, 40).Select(j => $"Synthetic record {builds}-{i}-{j}. Local catalogue sample {j + 1000}.");
            await File.WriteAllLinesAsync(Path.Combine(directory, $"{i}.md"), lines, token);
        }
        await index.Library.RefreshAsync(token);
        if (index.Library.Status is not { IndexedFiles: 12, FailedFiles: 0, PassageCount: > 0 })
            throw new InvalidDataException("Index incomplete");
        Interlocked.Increment(ref builds);
    }
    await Read();
    long firstOcrMs = clock.ElapsedMilliseconds;
    app.Refresh();
    long afterOcr = app.WorkingSet64;
    long startIndex = clock.ElapsedMilliseconds;
    await Build();
    long firstIndexMs = clock.ElapsedMilliseconds - startIndex;
    app.Refresh();
    long afterIndex = app.WorkingSet64;
    long appPrivate = 0, enginePrivate = 0;
    ulong minPhysical = ulong.MaxValue, minCommit = ulong.MaxValue;
    using var stop = new CancellationTokenSource();
    async Task Repeat(Func<Task> work)
    {
        while (!stop.IsCancellationRequested)
        {
            await work();
            await Task.Delay(50, token);
        }
    }
    using var control = new StreamReader(Console.OpenStandardInput());
    Console.WriteLine("ready");
    if (control.ReadLine() != "start") return 3;
    int startReads = reads, startBuilds = builds;
    var end = Task.Factory.StartNew(() => (Command: control.ReadLine(),
        Reads: Volatile.Read(ref reads), Builds: Volatile.Read(ref builds)),
        token, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    Console.WriteLine("active");
    var reader = Task.Run(() => Repeat(Read), token);
    var builder = Task.Run(() => Repeat(Build), token);
    try
    {
        while (!end.IsCompleted && !reader.IsCompleted && !builder.IsCompleted)
        {
            app.Refresh();
            engine.Refresh();
            long a = app.WorkingSet64, e = engine.WorkingSet64;
            appWorking = Math.Max(appWorking, a);
            engineWorking = Math.Max(engineWorking, e);
            jointWorking = Math.Max(jointWorking, a + e);
            appPrivate = Math.Max(appPrivate, app.PrivateMemorySize64);
            enginePrivate = Math.Max(enginePrivate, engine.PrivateMemorySize64);
            var memory = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
            if (!GlobalMemoryStatusEx(ref memory)) throw new System.ComponentModel.Win32Exception();
            minPhysical = Math.Min(minPhysical, memory.AvailablePhysical);
            minCommit = Math.Min(minCommit, memory.AvailablePageFile);
            jointPrivate = Math.Max(jointPrivate, app.PrivateMemorySize64 + engine.PrivateMemorySize64);
            samples++;
            await Task.Delay(40, token);
        }
    }
    finally
    {
        stop.Cancel();
        await Task.WhenAll(reader, builder);
    }
    var snapshot = await end;
    int windowReads = snapshot.Reads - startReads, windowBuilds = snapshot.Builds - startBuilds;
    if (snapshot.Command != "stop" || windowReads < 1 || windowBuilds < 1 || samples < 2) return 3;
    Console.WriteLine(JsonSerializer.Serialize(new { baseline, firstOcrMs, firstIndexMs, reads, builds,
        samples, afterOcr, afterIndex, windowReads, windowBuilds, minPhysical, minCommit,
        appWorking, engineWorking, jointWorking, appPrivate, enginePrivate, jointPrivate }));
    return 0;
}
finally { root.Delete(recursive: true); }

[DllImport("kernel32.dll", SetLastError = true)]
static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);

[StructLayout(LayoutKind.Sequential)]
struct MemoryStatus
{
    public uint Length, Load;
    public ulong TotalPhysical, AvailablePhysical, TotalPageFile, AvailablePageFile,
        TotalVirtual, AvailableVirtual, AvailableExtendedVirtual;
}
