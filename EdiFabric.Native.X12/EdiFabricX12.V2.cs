using System.Collections;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Text;

namespace EdiFabric.Native.X12;

/// <summary>Receives a block of <see cref="EdiFabricX12.ParseStream(ReadOnlySpan{byte}, ParseOutputHandler, ParseMode, string?)"/>'s output. The span is valid only during the call.</summary>
public delegate void ParseOutputHandler(ReadOnlySpan<byte> block);

/// <summary>What a streaming parse wrote.</summary>
/// <param name="Length">The total bytes written.</param>
/// <param name="Offset">Where the validation and acknowledgment section starts; 0 in mode 1.</param>
public readonly record struct ParseStreamResult(long Length, long Offset);

/// <summary>
/// The functions added in ediFabric Native 2.0.0: models by value, build by the models, the streaming parse,
/// and split and merge sessions.
/// </summary>
public static partial class EdiFabricX12
{
    /* ------------------------------------------------------------------ */
    /* Models by value                                                     */
    /* ------------------------------------------------------------------ */

    /// <summary>
    /// Adds a model (Native JSON) by value, as well as or instead of the map. <paramref name="key"/> is a map key
    /// ("850", "850:004010", "837:005010X222A1:sender", ...); without one the model is added under
    /// {transaction}:{version} and {transaction}:{model} of each of its messages. The model is copied, and a key
    /// added already is replaced. A parse or split looks in the models added first, then in the map.
    /// Throws 641 (ModelIncorrect) when the JSON isn't a model or has nothing to map it by.
    /// </summary>
    public static void AddModel(string model, string? key = null) => AddModel(Encoding.UTF8.GetBytes(model), key);

    /// <inheritdoc cref="AddModel(string, string?)"/>
    public static unsafe void AddModel(ReadOnlySpan<byte> model, string? key = null)
    {
        var keyBytes = key is null ? Array.Empty<byte>() : Encoding.UTF8.GetBytes(key);
        fixed (byte* keyPointer = keyBytes)
        fixed (byte* modelPointer = model)
        {
            Check(NativeMethods.AddModel(keyPointer, keyBytes.Length, modelPointer, model.Length), "add_model");
        }
    }

    /// <summary>Removes the model added under <paramref name="key"/>; 642 (ModelNotFound) when there's none.</summary>
    public static unsafe void RemoveModel(string key)
    {
        var bytes = Encoding.UTF8.GetBytes(key);
        fixed (byte* pointer = bytes)
        {
            Check(NativeMethods.RemoveModel(pointer, bytes.Length), "remove_model");
        }
    }

    /// <summary>Removes every model added with <see cref="AddModel(string, string?)"/>; the map stays.</summary>
    public static void ClearModels() => Check(NativeMethods.ClearModels(), "clear_models");

    /// <summary>The number of keys models were added under.</summary>
    public static int CountModels() => NativeMethods.CountModels();

    /* ------------------------------------------------------------------ */
    /* Build by the models                                                 */
    /* ------------------------------------------------------------------ */

    /// <summary>
    /// Builds X12 EDI from JSON by the model of each transaction, found as a parse finds it (the map and the models
    /// added) from its ST and the GS and ISA it's in, or by <paramref name="model"/>, a map's model name. JSON with
    /// typed numbers must be built with this, not <see cref="Build"/>.
    /// </summary>
    public static unsafe string BuildWithModels(string json, string? postfix = null, string? model = null, int capacity = 0)
    {
        var inputBytes = Encoding.UTF8.GetBytes(json);
        var postfixBytes = postfix is null ? null : Encoding.UTF8.GetBytes(postfix + "\0");
        var modelBytes = model is null ? Array.Empty<byte>() : Encoding.UTF8.GetBytes(model);
        var currentCapacity = capacity > 0 ? capacity : Math.Max(4096, inputBytes.Length);

        while (true)
        {
            var output = new byte[currentCapacity];
            int length;
            int rc;

            fixed (byte* inputPointer = inputBytes)
            fixed (byte* postfixPointer = postfixBytes)
            fixed (byte* modelPointer = modelBytes)
            fixed (byte* outputPointer = output)
            {
                rc = NativeMethods.BuildWithModels(
                    inputPointer, inputBytes.Length,
                    postfixPointer,
                    modelPointer, modelBytes.Length,
                    outputPointer, currentCapacity,
                    &length);
            }

            if (rc == InsufficientCapacity)
            {
                currentCapacity = length > currentCapacity ? length : currentCapacity * 2;
                continue;
            }

            Check(rc, "build_with_models");
            return Encoding.UTF8.GetString(output, 0, length);
        }
    }

    /* ------------------------------------------------------------------ */
    /* Streaming parse                                                     */
    /* ------------------------------------------------------------------ */

    /// <summary>
    /// Parses a whole interchange, writing the output to <paramref name="output"/> as it's made, in blocks.
    /// Nothing is kept in memory: for large files written to a file or a response.
    /// </summary>
    public static ParseStreamResult ParseStream(ReadOnlySpan<byte> edi, Stream output, ParseMode mode = ParseMode.Json, string? config = null)
    {
        ArgumentNullException.ThrowIfNull(output);
        return ParseStream(edi, block => output.Write(block), mode, config);
    }

    /// <summary>
    /// Parses a whole interchange, giving the output to <paramref name="handler"/> as it's made, in blocks.
    /// An exception thrown by the handler stops the parse and is thrown again here.
    /// </summary>
    public static unsafe ParseStreamResult ParseStream(ReadOnlySpan<byte> edi, ParseOutputHandler handler, ParseMode mode = ParseMode.Json, string? config = null)
    {
        ArgumentNullException.ThrowIfNull(handler);
        var configBytes = config is null ? Array.Empty<byte>() : Encoding.UTF8.GetBytes(config);
        var state = new StreamState(handler);
        var handle = GCHandle.Alloc(state);
        try
        {
            long length;
            long offset;
            int rc;
            fixed (byte* inputPointer = edi)
            fixed (byte* configPointer = configBytes)
            {
                rc = NativeMethods.ParseStream(
                    inputPointer, edi.Length,
                    (int)mode,
                    configPointer, configBytes.Length,
                    &WriteBlock, (void*)GCHandle.ToIntPtr(handle),
                    &length, &offset);
            }

            state.Failure?.Throw();
            Check(rc, "parse_stream");
            return new ParseStreamResult(length, offset);
        }
        finally
        {
            handle.Free();
        }
    }

    /// <inheritdoc cref="ParseStream(ReadOnlySpan{byte}, ParseOutputHandler, ParseMode, string?)"/>
    public static ParseStreamResult ParseStream(string edi, ParseOutputHandler handler, ParseMode mode = ParseMode.Json, string? config = null)
        => ParseStream(Encoding.UTF8.GetBytes(edi), handler, mode, config);

    /// <inheritdoc cref="ParseStream(ReadOnlySpan{byte}, Stream, ParseMode, string?)"/>
    public static ParseStreamResult ParseStream(string edi, Stream output, ParseMode mode = ParseMode.Json, string? config = null)
        => ParseStream(Encoding.UTF8.GetBytes(edi), output, mode, config);

    private sealed class StreamState(ParseOutputHandler handler)
    {
        public ParseOutputHandler Handler { get; } = handler;

        public ExceptionDispatchInfo? Failure { get; set; }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe int WriteBlock(byte* data, int length, void* state)
    {
        var target = (StreamState)GCHandle.FromIntPtr((IntPtr)state).Target!;
        try
        {
            target.Handler(new ReadOnlySpan<byte>(data, length));
            return 0;
        }
        catch (Exception exception)
        {
            // Never let an exception unwind into the native library.
            target.Failure = ExceptionDispatchInfo.Capture(exception);
            return 1;
        }
    }

    /* ------------------------------------------------------------------ */
    /* Sessions                                                            */
    /* ------------------------------------------------------------------ */

    /// <summary>
    /// Opens a split session. The config must contain a split section with segment_id. Unlike
    /// <see cref="StartSplit(string, ParseMode, string?)"/>, any number of sessions can be open at once, on different
    /// threads. Dispose it when done.
    /// </summary>
    public static SplitSession OpenSplit(string edi, ParseMode mode = ParseMode.Json, string? config = null)
        => OpenSplit(Encoding.UTF8.GetBytes(edi), mode, config);

    /// <inheritdoc cref="OpenSplit(string, ParseMode, string?)"/>
    public static unsafe SplitSession OpenSplit(ReadOnlySpan<byte> edi, ParseMode mode = ParseMode.Json, string? config = null)
    {
        var configBytes = config is null ? Array.Empty<byte>() : Encoding.UTF8.GetBytes(config);
        long session;
        fixed (byte* inputPointer = edi)
        fixed (byte* configPointer = configBytes)
        {
            Check(NativeMethods.SplitOpen(inputPointer, edi.Length, (int)mode, configPointer, configBytes.Length, &session), "split_open");
        }

        return new SplitSession(session);
    }

    /// <summary>Opens a merge session from a full interchange JSON document. Dispose it when done.</summary>
    public static unsafe MergeSession OpenMerge(string json)
    {
        var bytes = Encoding.UTF8.GetBytes(json);
        long session;
        fixed (byte* pointer = bytes)
        {
            Check(NativeMethods.MergeOpen(pointer, bytes.Length, &session), "merge_open");
        }

        return new MergeSession(session);
    }

    /// <summary>Opens a merge session that builds by the models, as <see cref="BuildWithModels"/> does.</summary>
    public static unsafe MergeSession OpenMergeWithModels(string json, string? model = null)
    {
        var bytes = Encoding.UTF8.GetBytes(json);
        var modelBytes = model is null ? Array.Empty<byte>() : Encoding.UTF8.GetBytes(model);
        long session;
        fixed (byte* pointer = bytes)
        fixed (byte* modelPointer = modelBytes)
        {
            Check(NativeMethods.MergeOpenWithModels(pointer, bytes.Length, modelPointer, modelBytes.Length, &session), "merge_open_with_models");
        }

        return new MergeSession(session);
    }
}

/// <summary>A split or merge of its own. Use one session from one thread at a time.</summary>
public abstract class EdiFabricSession : IDisposable
{
    private long _handle;
    private bool _closed;

    private protected EdiFabricSession(long handle) => _handle = handle;

    /// <summary>The native session handle.</summary>
    public long Handle
    {
        get
        {
            ObjectDisposedException.ThrowIf(_closed, this);
            return _handle;
        }
    }

    private protected unsafe byte[] Result(int size)
    {
        var buffer = new byte[size];
        fixed (byte* pointer = buffer)
        {
            EdiFabricX12.Check(NativeMethods.SessionResult(Handle, pointer, size), "session_result");
        }

        return buffer;
    }

    /// <summary>Releases the session. Disposing it again does nothing.</summary>
    public void Dispose()
    {
        Close(throwOnError: true);
        GC.SuppressFinalize(this);
    }

    ~EdiFabricSession() => Close(throwOnError: false);

    private void Close(bool throwOnError)
    {
        if (_closed)
            return;

        _closed = true;
        var rc = NativeMethods.SessionClose(_handle);
        // clear_cache closes every session, so one already gone isn't an error.
        if (throwOnError && rc != 0 && rc != (int)EdiFabricErrorCode.SessionNotFound)
            EdiFabricX12.Check(rc, "session_close");
    }
}

/// <summary>A split opened with <see cref="EdiFabricX12.OpenSplit(string, ParseMode, string?)"/>. Enumerate it for the payloads.</summary>
public sealed class SplitSession : EdiFabricSession, IEnumerable<SplitPart>
{
    internal SplitSession(long handle)
        : base(handle)
    {
    }

    /// <summary>Advances one step. <see cref="SplitPart.Payload"/> is empty on steps without data.</summary>
    public unsafe SplitPart Next()
    {
        int size;
        int offset;
        byte last;
        EdiFabricX12.Check(NativeMethods.SplitNext(Handle, &size, &offset, &last), "split_next");
        return new SplitPart(size > 0 ? Result(size) : Array.Empty<byte>(), offset, last != 0);
    }

    /// <summary>Every payload, until the last step.</summary>
    public IEnumerator<SplitPart> GetEnumerator()
    {
        while (true)
        {
            var part = Next();
            if (part.Payload.Length > 0)
                yield return part;

            if (part.IsLast)
                yield break;
        }
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}

/// <summary>A merge opened with <see cref="EdiFabricX12.OpenMerge"/> or <see cref="EdiFabricX12.OpenMergeWithModels"/>. Enumerate it for the X12 segments.</summary>
public sealed class MergeSession : EdiFabricSession, IEnumerable<byte[]>
{
    internal MergeSession(long handle)
        : base(handle)
    {
    }

    /// <summary>The next segment, or null at the end.</summary>
    public unsafe byte[]? Next()
    {
        int size;
        EdiFabricX12.Check(NativeMethods.MergeNext(Handle, &size), "merge_next");
        return size > 0 ? Result(size) : null;
    }

    /// <summary>Every segment, to the end.</summary>
    public IEnumerator<byte[]> GetEnumerator()
    {
        while (Next() is { } segment)
            yield return segment;
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
