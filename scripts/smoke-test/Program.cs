// Checks that the EdiFabric.Native.X12 package loads the native library it bundles, and every 2.0.0 function on it.
// EDIFABRIC_SAMPLES is the folder with map/model837P.json and edi/837p.txt (EdiFabricNativeExample in the repository).
// Uses the demo serial unless EDIFABRIC_SERIAL is set: one token and a few parses, inside its daily quota.
using System.Text;
using System.Text.Json;
using EdiFabric.Native.X12;

var version = EdiFabricX12.Load();
var loaded = EdiFabricX12.ResolvedLibraryPath ?? "(default .NET probing)";
Console.WriteLine($"loaded {loaded}");
if (!loaded.Contains($"{Path.DirectorySeparatorChar}runtimes{Path.DirectorySeparatorChar}") && Environment.GetEnvironmentVariable("EDIFABRIC_X12_LIB") is null)
    throw new InvalidOperationException($"Expected the library from the package's runtimes folder, got {loaded}");
Console.WriteLine($"GetAppVersion -> {version}");
if (version < 200)
    throw new InvalidOperationException($"Expected ediFabric Native 2.0.0 or later, got {version}");

// The license check uses OpenSSL on Linux, which loading alone doesn't.
var serial = Environment.GetEnvironmentVariable("EDIFABRIC_SERIAL");
EdiFabricX12.EnsureToken(string.IsNullOrEmpty(serial) ? "bd96a836feca45cb91c86ee65d281f52" : serial, 3600);
Console.WriteLine("EnsureToken -> ok");

var samples = Environment.GetEnvironmentVariable("EDIFABRIC_SAMPLES")
    ?? throw new InvalidOperationException("Set EDIFABRIC_SAMPLES to the folder with map/ and edi/.");

static void Expect(bool condition, string what)
{
    if (!condition)
        throw new InvalidOperationException($"FAILED: {what}");
    Console.WriteLine($"ok: {what}");
}

// Models by value: the sample model, so nothing is downloaded.
EdiFabricX12.AddModel(File.ReadAllBytes(Path.Combine(samples, "map", "model837P.json")));
Expect(EdiFabricX12.CountModels() > 0, "AddModel, CountModels");
var edi = File.ReadAllBytes(Path.Combine(samples, "edi", "837p.txt"));

// Typed numbers, then BuildWithModels back to the same EDI.
var typed = JsonSerializer.Serialize(new { json = new { typed_numbers = true } });
var parsed = EdiFabricX12.Parse(edi, ParseMode.JsonValidate, typed);
Expect(parsed.Transactions.Replace(" ", "").Contains("\"TotalClaimChargeAmount_02\":100,"), "Parse with typed numbers");
var rebuilt = EdiFabricX12.BuildWithModels(parsed.Transactions, "\n");
Expect(rebuilt.Replace("\r", "").Trim() == Encoding.UTF8.GetString(edi).Replace("\r", "").Trim(), "BuildWithModels round trip");

// ParseStream gives the same output as Parse, in blocks; an exception in the handler stops it and is thrown again.
using (var sink = new MemoryStream())
{
    var streamed = EdiFabricX12.ParseStream(edi, sink, ParseMode.JsonValidate, typed);
    Expect(Encoding.UTF8.GetString(sink.ToArray()) == parsed.Output && streamed.Length == sink.Length && streamed.Offset == parsed.Offset,
        "ParseStream == Parse");
}

try
{
    EdiFabricX12.ParseStream(edi, (ParseOutputHandler)(_ => throw new IOException("disk full")));
    throw new InvalidOperationException("FAILED: ParseStream ignored the handler's exception");
}
catch (IOException)
{
    Console.WriteLine("ok: ParseStream throws the handler's exception");
}

// Two split sessions at once, on two threads.
var splitConfig = JsonSerializer.Serialize(new { split = new { segment_id = "LX", segment_depth = 6, loop_id = "2400" } });
var counts = new int[2];
Parallel.For(0, 2, index =>
{
    using var session = EdiFabricX12.OpenSplit(edi, ParseMode.Json, splitConfig);
    counts[index] = session.Count();
});
Expect(counts[0] > 0 && counts[0] == counts[1], $"split sessions on two threads ({counts[0]}, {counts[1]})");

// A merge by the models gives the segments BuildWithModels gives.
var merge = EdiFabricX12.OpenMergeWithModels(parsed.Transactions);
var merged = string.Concat(merge.Select(segment => Encoding.UTF8.GetString(segment)));
merge.Dispose();
Expect(merged == EdiFabricX12.BuildWithModels(parsed.Transactions), "OpenMergeWithModels");
try
{
    merge.Next();
    throw new InvalidOperationException("FAILED: a disposed session was used");
}
catch (ObjectDisposedException)
{
    Console.WriteLine("ok: a disposed session can't be used");
}

EdiFabricX12.ClearModels();
Expect(EdiFabricX12.CountModels() == 0, "ClearModels");
try
{
    EdiFabricX12.RemoveModel("837");
    throw new InvalidOperationException("FAILED: RemoveModel of a key never added");
}
catch (EdiFabricException exception)
{
    Expect(exception.Code == (int)EdiFabricErrorCode.ModelNotFound, "RemoveModel of a key never added -> 642");
}

Console.WriteLine("smoke test passed");
