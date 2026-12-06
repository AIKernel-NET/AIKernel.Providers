using System.Buffers.Binary;
using System.Text.Json;
using AIKernel.Abstractions.Providers;
using AIKernel.Dtos.Providers;
using AIKernel.Dtos.Providers.SpeechRecognition;
using AIKernel.Providers.Stt;

internal static class StreamingAcceptance
{
    internal static async Task RunAsync(LocalSpeechRecognitionProvider provider, string fixtures)
    {
        using var manifest = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(fixtures, "cases.json")));
        var english = manifest.RootElement.GetProperty("cases").EnumerateArray()
            .First(entry => entry.GetProperty("language").GetString() == "en");
        byte[] wave = File.ReadAllBytes(Path.Combine(fixtures, english.GetProperty("file").GetString()!));
        var pcm = GetFixturePcm(wave);
        var options = new StreamingTranscriptionOptions
        {
            Format = new PcmFormat { SampleFormat = "s16le", SampleRate = 16000, Channels = 1 },
            Language = "en",
            EmitPartials = true
        };

        bool enumerated = false, finished = false, receivedBeforeEnd = false;
        async IAsyncEnumerable<AudioChunk> ReadAudio()
        {
            enumerated = true;
            const int chunkBytes = 11999; // Split some PCM16 samples across chunk boundaries.
            for (int offset = 0; offset < pcm.Length; offset += chunkBytes)
            {
                await Task.Yield();
                yield return new AudioChunk { Data = pcm.Slice(offset, Math.Min(chunkBytes, pcm.Length - offset)) };
            }
            finished = true;
        }

        var events = new List<TranscriptionEvent>();
        await foreach (var item in provider.TranscribeStreamingAsync(ReadAudio(), options))
        {
            events.Add(item);
            if (!finished && item is TranscriptionEvent.Partial or TranscriptionEvent.SegmentFinalized)
                receivedBeforeEnd = true;
        }

        var segments = events.OfType<TranscriptionEvent.SegmentFinalized>().Select(item => item.Segment).ToArray();
        var duration = TimeSpan.FromTicks(pcm.Length / 2 * 625L);
        if (!receivedBeforeEnd || !events.OfType<TranscriptionEvent.Partial>().Any() || segments.Length == 0 ||
            events.OfType<TranscriptionEvent.Completed>().Count() != 1 ||
            events.Last() is not TranscriptionEvent.Completed completed || completed.Duration != duration ||
            !segments.Select(s => s.Index).SequenceEqual(Enumerable.Range(0, segments.Length)) ||
            segments.Any(s => s.Start < TimeSpan.Zero || s.Start >= s.End || s.End > duration))
            throw new InvalidDataException("Missing, duplicated, or out-of-range stream events.");

        enumerated = false;
        try
        {
            await foreach (var item in provider.TranscribeStreamingAsync(ReadAudio(), options with { Vad = VadMode.External }))
                throw new InvalidDataException($"Received unexpected event {item.GetType().Name} with external VAD.");
            throw new InvalidDataException("External VAD streaming was accepted.");
        }
        catch (ProviderOperationException error) when (error.Error.Code == ProviderErrorCodes.UnsupportedOption && !enumerated) { }

        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        try
        {
            await foreach (var item in provider.TranscribeStreamingAsync(ReadAudio(), options, cancellationToken: cancellation.Token))
                throw new InvalidDataException($"Received unexpected event {item.GetType().Name} after cancellation.");
            throw new InvalidDataException("The cancelled stream completed.");
        }
        catch (OperationCanceledException) when (!enumerated) { }

        await CheckBatchRegionsAsync(provider, wave);
    }

    private static async Task CheckBatchRegionsAsync(LocalSpeechRecognitionProvider provider, byte[] wave)
    {
        var region = new SpeechRegion(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(5));
        var request = new TranscriptionRequest
        {
            Audio = new AudioSource.Bytes(wave, "audio/wav"),
            Language = "en",
            Vad = VadMode.External,
            SpeechRegions = [region]
        };
        var result = await provider.TranscribeAsync(request);
        if (result.Segments.Count == 0 || result.Segments.Any(s => s.Start < region.Start || s.End > region.End))
            throw new InvalidDataException("External VAD timestamps must refer to the source audio.");
        if ((await provider.TranscribeAsync(request with { SpeechRegions = [] })).Segments.Count != 0)
            throw new InvalidDataException("An empty region list produced speech.");
        try
        {
            await provider.TranscribeAsync(request with { SpeechRegions = [new SpeechRegion(region.End, region.Start)] });
            throw new InvalidDataException("A reversed region was accepted.");
        }
        catch (ProviderOperationException error) when (error.Error.Code == ProviderErrorCodes.InvalidRequest) { }
    }

    private static ReadOnlyMemory<byte> GetFixturePcm(byte[] wave)
    {
        bool formatVerified = false;
        for (int offset = 12; offset <= wave.Length - 8;)
        {
            var tag = wave.AsSpan(offset, 4);
            int size = BinaryPrimitives.ReadInt32LittleEndian(wave.AsSpan(offset + 4));
            int start = offset + 8;
            if (size < 0 || size > wave.Length - start)
                break;
            if (tag.SequenceEqual("fmt "u8) && size >= 16)
            {
                var format = wave.AsSpan(start, size);
                formatVerified = BinaryPrimitives.ReadUInt16LittleEndian(format) == 1 &&
                    BinaryPrimitives.ReadUInt16LittleEndian(format[2..]) == 1 &&
                    BinaryPrimitives.ReadInt32LittleEndian(format[4..]) == 16000 &&
                    BinaryPrimitives.ReadUInt16LittleEndian(format[14..]) == 16;
            }
            if (tag.SequenceEqual("data"u8) && formatVerified)
                return wave.AsMemory(start, size);
            offset = checked(start + size + (size & 1));
        }
        throw new InvalidDataException("The English fixture requires mono PCM16 at 16 kHz.");
    }
}
