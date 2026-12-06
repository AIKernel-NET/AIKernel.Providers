using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using AIKernel.Dtos.Providers;
using AIKernel.Dtos.Providers.SpeechRecognition;

namespace AIKernel.Providers.Stt;

public sealed partial class LocalSpeechRecognitionProvider
{
    private static readonly PcmFormat StreamFormat = new() { Channels = 1, SampleRate = 16000, SampleFormat = "s16le" };
    private const int BytesPerSecond = 2 * Pcm16Wave.ModelSampleRate;

    /// <inheritdoc />
    public async IAsyncEnumerable<TranscriptionEvent> TranscribeStreamingAsync(IAsyncEnumerable<AudioChunk> audio,
        StreamingTranscriptionOptions options, IAsyncEnumerable<SpeechRegion>? speechRegions = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (options is null || audio is null)
            throw Error(ProviderErrorCodes.InvalidRequest, "Audio and stream options are required.");
        if (options.Vad is not (null or VadMode.Off))
            throw Error(ProviderErrorCodes.UnsupportedOption, "Streaming with this VAD mode is unsupported.");
        if (speechRegions is not null)
            throw Error(ProviderErrorCodes.InvalidRequest, "A region stream requires external VAD.");
        if (options.Format != StreamFormat)
            throw Error(ProviderErrorCodes.UnsupportedFormat, "Expected mono 16 kHz signed little-endian PCM.");
        if (options.ModelId is not (null or WhisperModel.ModelId) || !Available)
            throw NotRegistered();
        string? language = ResolveLanguage(options.Language);
        byte[] window = new byte[BytesPerSecond * settings.StreamWindowSeconds];
        int used = 0, sequence = 0;
        long received = 0, committed = 0;
        long limit = Math.Min(settings.MaxRequestBytes, settings.MaxAudioDuration.Ticks / 625L * 2);
        await foreach (var chunk in audio.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (chunk is null)
                throw Error(ProviderErrorCodes.InvalidRequest, "Null PCM chunk.");
            if (chunk.Data.Length > limit - received)
                throw Error(ProviderErrorCodes.InputLimitExceeded, "PCM stream limit exceeded.");
            received += chunk.Data.Length;
            var data = chunk.Data;
            while (!data.IsEmpty)
            {
                cancellationToken.ThrowIfCancellationRequested();
                bool partial = options.EmitPartials == true && used < window.Length / 2;
                int boundary = partial ? window.Length / 2 : window.Length;
                int take = Math.Min(boundary - used, data.Length);
                data[..take].CopyTo(window.AsMemory(used));
                used += take;
                data = data[take..];
                if (used != boundary) continue;
                var result = await RecognizeWindowAsync(window, used, language, cancellationToken).ConfigureAwait(false);
                language ??= result.Language;
                if (partial)
                {
                    if (result.Text.Length != 0)
                        yield return new TranscriptionEvent.Partial(result.Text) { Offset = SampleTime(committed) };
                    continue;
                }
                foreach (var segment in result.Segments)
                    yield return FinalEvent(segment, sequence++, SampleTime(committed));
                committed += used;
                used = 0;
            }
        }
        cancellationToken.ThrowIfCancellationRequested();
        if (used % 2 != 0)
            throw Error(SpeechRecognitionErrorCodes.DecodeFailed, "Incomplete PCM sample at end of stream.");
        if (used > 0)
        {
            var result = await RecognizeWindowAsync(window, used, language, cancellationToken).ConfigureAwait(false);
            foreach (var segment in result.Segments)
                yield return FinalEvent(segment, sequence++, SampleTime(committed));
        }
        yield return new TranscriptionEvent.Completed(SampleTime(received)) { Offset = SampleTime(received) };
    }

    private static TimeSpan SampleTime(long bytes) => TimeSpan.FromTicks(bytes / 2 * 625);

    private static TranscriptionEvent FinalEvent(TranscriptionSegment segment, int index, TimeSpan offset)
    {
        var adjusted = segment with { Index = index, Start = offset + segment.Start, End = offset + segment.End };
        return new TranscriptionEvent.SegmentFinalized(adjusted) { Offset = adjusted.Start };
    }

    private async Task<TranscriptionResult> RecognizeWindowAsync(byte[] data, int length, string? language, CancellationToken ct)
    {
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            var current = Available ? model! : throw NotRegistered();
            var samples = new float[length / 2];
            for (int i = 0; i < samples.Length; i++)
                samples[i] = BinaryPrimitives.ReadInt16LittleEndian(data.AsSpan(i * 2)) / 32768f;
            var wave = new Pcm16Wave(samples, SampleTime(length));
            return await Task.Run(() => Recognize(current, wave, language, TimestampGranularity.Segment, null, ct), ct)
                .ConfigureAwait(false);
        }
        finally { gate.Release(); }
    }
}
