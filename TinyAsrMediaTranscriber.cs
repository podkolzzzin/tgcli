using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace TgCli;

internal sealed class TinyAsrMediaTranscriber : IMediaTranscriber
{
    private const int SampleRate = 16000;
    private const int MaximumSegments = 32000;
    private const int MaximumTranscriptCharacters = 1024 * 1024;
    private const string ModelName = "tinyasr";
    private static readonly uint Threads = (uint)Math.Clamp(Environment.ProcessorCount, 1, 4);
    private Native.Model? model;
    private string? loadedPack;

    public async Task<MediaTranscript> TranscribeAsync(string path, string language, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var assets = EmbeddedTranscriptionAssets.Default;
        await using var audio = await MediaDecoder.DecodeAsync(path, assets.DecoderPath, null, cancellationToken);
        using var wav = File.OpenRead(audio.Path);
        var sampleCount = (int)(MediaDecoder.SeekToPcm(wav) / sizeof(short));
        var pcmStart = wav.Position;
        if (language == "auto")
        {
            var probe = new float[Math.Min(sampleCount, SampleRate * 60)];
            ReadSamples(wav, probe);
            cancellationToken.ThrowIfCancellationRequested();
            language = DetectLanguage(assets.DirectoryPath, probe);
            cancellationToken.ThrowIfCancellationRequested();
            if (language.Length == 0)
                return new(ModelName, "auto", []);
            wav.Position = pcmStart;
        }

        var (pack, code) = TinyAsrModels.Select(language);
        var error = new byte[512];
        if (model is null || pack != loadedPack)
        {
            var weights = await TinyAsrModels.ReadPackAsync(assets.DirectoryPath, pack, cancellationToken);
            var vad = TinyAsrModels.ReadBundled(assets.DirectoryPath, "silero_vad.onnx.gz");
            cancellationToken.ThrowIfCancellationRequested();
            var replacement = Native.tinyasr_load(weights, (nuint)weights.Length, vad, (nuint)vad.Length, error, (nuint)error.Length);
            EnsureLoaded(replacement, error);
            Native.tinyasr_set_threads(replacement, Threads);
            model?.Dispose();
            model = replacement;
            loadedPack = pack;
        }

        cancellationToken.ThrowIfCancellationRequested();
        using var file = Native.tinyasr_file_new(model, code, 0, error, (nuint)error.Length);
        EnsureLoaded(file, error);
        var segments = new List<TranscriptSegment>();
        var textLength = 0;
        var samples = new float[SampleRate];
        while (sampleCount > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var count = Math.Min(sampleCount, samples.Length);
            ReadSamples(wav, samples.AsSpan(0, count));
            Native.tinyasr_file_push(file, samples, (nuint)count);
            sampleCount -= count;
            Drain();
        }
        cancellationToken.ThrowIfCancellationRequested();
        Native.tinyasr_file_finish(file);
        Drain();
        return new(ModelName, language, segments);

        void Drain()
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var json = Marshal.PtrToStringUTF8(Native.tinyasr_file_next(file));
                cancellationToken.ThrowIfCancellationRequested();
                if (json is null)
                    return;
                using var document = JsonDocument.Parse(json);
                var text = new StringBuilder();
                double start = 0, end = 0;
                foreach (var word in document.RootElement.EnumerateArray())
                {
                    if (text.Length == 0)
                        start = word.GetProperty("start").GetDouble();
                    else if (!word.TryGetProperty("join", out var join) || !join.GetBoolean())
                        text.Append(' ');
                    text.Append(word.GetProperty("text").GetString());
                    end = word.GetProperty("end").GetDouble();
                    if (text.Length > MaximumTranscriptCharacters - textLength)
                        throw new InvalidOperationException("Generated transcription exceeded the supported output size.");
                }
                if (text.Length == 0)
                    continue;
                if (segments.Count == MaximumSegments)
                    throw new InvalidOperationException("Generated transcription exceeded the supported segment count.");
                segments.Add(new(start, end, text.ToString()));
                textLength += text.Length;
            }
        }
    }

    private static string DetectLanguage(string directory, float[] samples)
    {
        var weights = TinyAsrModels.ReadBundled(directory, "tinylid.bin.gz");
        var vad = TinyAsrModels.ReadBundled(directory, "silero_vad.onnx.gz");
        using var lid = Native.tinylid_load(weights, (nuint)weights.Length);
        if (lid.IsInvalid || Native.tinylid_set_vad(lid, vad, (nuint)vad.Length) != 0)
            throw new InvalidOperationException("Unable to load TinyASR language identification.");
        Native.tinylid_set_threads(lid, Threads);
        var language = new byte[32];
        var result = Native.tinylid_detect(lid, samples, (nuint)samples.Length, TinyAsrModels.DetectionCandidates,
            language, (nuint)language.Length, IntPtr.Zero);
        if (result < 0)
            throw new InvalidOperationException("TinyASR language identification failed.");
        return result == 0 ? "" : ReadCString(language);
    }

    private static void ReadSamples(Stream stream, Span<float> samples)
    {
        Span<byte> buffer = stackalloc byte[8192];
        while (!samples.IsEmpty)
        {
            var count = Math.Min(samples.Length, buffer.Length / sizeof(short));
            stream.ReadExactly(buffer[..(count * sizeof(short))]);
            for (var i = 0; i < count; i++)
                samples[i] = BinaryPrimitives.ReadInt16LittleEndian(buffer[(i * sizeof(short))..]) / 32768f;
            samples = samples[count..];
        }
    }

    private static string ReadCString(byte[] bytes) =>
        Encoding.UTF8.GetString(bytes.AsSpan(0, Array.IndexOf(bytes, (byte)0)));

    private static void EnsureLoaded(SafeHandle handle, byte[] error)
    {
        if (!handle.IsInvalid)
            return;
        handle.Dispose();
        throw new InvalidOperationException($"Unable to initialize TinyASR. {ReadCString(error)}");
    }

    public ValueTask DisposeAsync()
    {
        model?.Dispose();
        model = null;
        return ValueTask.CompletedTask;
    }

    private static class Native
    {
        private const string Library = "tinyasr";

        static Native()
        {
            NativeLibrary.SetDllImportResolver(typeof(Native).Assembly, (name, _, _) =>
            {
                if (name != Library)
                    return IntPtr.Zero;
                var filename = OperatingSystem.IsWindows() ? "tinyasr.dll"
                    : OperatingSystem.IsMacOS() ? "libtinyasr.dylib" : "libtinyasr.so";
                return NativeLibrary.Load(Path.Combine(EmbeddedTranscriptionAssets.Default.DirectoryPath, filename));
            });
        }

        internal sealed class Model() : SafeHandleZeroOrMinusOneIsInvalid(true)
        {
            protected override bool ReleaseHandle() { tinyasr_free(handle); return true; }
        }

        internal sealed class Recognition() : SafeHandleZeroOrMinusOneIsInvalid(true)
        {
            protected override bool ReleaseHandle() { tinyasr_file_free(handle); return true; }
        }

        internal sealed class LanguageId() : SafeHandleZeroOrMinusOneIsInvalid(true)
        {
            protected override bool ReleaseHandle() { tinylid_free(handle); return true; }
        }

        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        internal static extern Model tinyasr_load(byte[] weights, nuint size, byte[] vad, nuint vadSize, [Out] byte[] error, nuint errorSize);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        private static extern void tinyasr_free(IntPtr model);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        internal static extern void tinyasr_set_threads(Model model, uint threads);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        internal static extern Recognition tinyasr_file_new(Model model, [MarshalAs(UnmanagedType.LPUTF8Str)] string language,
            uint beam, [Out] byte[] error, nuint errorSize);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        internal static extern void tinyasr_file_push(Recognition file, float[] samples, nuint count);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        internal static extern IntPtr tinyasr_file_next(Recognition file);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        internal static extern void tinyasr_file_finish(Recognition file);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        private static extern void tinyasr_file_free(IntPtr file);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        internal static extern LanguageId tinylid_load(byte[] weights, nuint size);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        private static extern void tinylid_free(IntPtr lid);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int tinylid_set_vad(LanguageId lid, byte[] vad, nuint size);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        internal static extern void tinylid_set_threads(LanguageId lid, uint threads);
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int tinylid_detect(LanguageId lid, float[] samples, nuint count,
            [MarshalAs(UnmanagedType.LPUTF8Str)] string candidates, [Out] byte[] language, nuint size, IntPtr probability);
    }
}
