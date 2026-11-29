namespace AIKernel.Providers.Tts;

/// <summary>Executes speech requests and describes the runtime currently handling them.</summary>
public interface ITtsEngine
{
    /// <summary>Describes runtime capabilities.</summary>
    Task<TtsRuntimeHealth?> GetHealthAsync(CancellationToken cancellationToken);
    /// <summary>Produces a complete WAV with actual execution identity.</summary>
    Task<TtsRenderResult> SynthesizeAsync(TtsRenderRequest request, CancellationToken cancellationToken);
}

/// <summary>Runtime identity and supported optional request fields.</summary>
public sealed record TtsRuntimeHealth(string? Engine, string[]? Languages, string[]? Voices, string[]? Features = null);

/// <summary>Speech input and optional immutable selections.</summary>
public sealed record TtsRenderRequest(string Text, string Language, string Voice, double Speed,
    string? ModelId = null, string? ModelRevision = null, string? PresetId = null, string? PresetRevision = null,
    string? DictionaryRevision = null, string? FallbackPolicy = null)
{
    internal IEnumerable<KeyValuePair<string, string?>> Selections()
    {
        yield return new("model_id", ModelId);
        yield return new("model_revision", ModelRevision);
        yield return new("preset_id", PresetId);
        yield return new("preset_revision", PresetRevision);
        yield return new("dictionary_revision", DictionaryRevision);
        yield return new("fallback_policy", FallbackPolicy);
    }
}

/// <summary>PCM WAV and the actual runtime-reported selections.</summary>
public sealed record TtsRenderResult(byte[] Wave, string? Engine, string? Voice, string? ModelId = null,
    string? ModelRevision = null, string? PresetId = null, string? PresetRevision = null,
    string? DictionaryRevision = null, bool? UsedFallback = null, string? FallbackReason = null);

/// <summary>Failure reported by an installed speech engine.</summary>
public sealed class TtsEngineException(string code, string message) : Exception(message)
{
    /// <summary>Machine-readable runtime error.</summary>
    public string Code { get; } = code;
}

internal sealed class HttpTtsEngine(TtsSettings settings) : ITtsEngine
{
    public async Task<TtsRuntimeHealth?> GetHealthAsync(CancellationToken cancellationToken)
    {
        using var response = await TtsRuntimeClient.HealthAsync(settings.Endpoint!, cancellationToken).ConfigureAwait(false);
        CheckStatus(response);
        return await TtsRuntimeClient.ReadHealthAsync(response, cancellationToken).ConfigureAwait(false);
    }

    public async Task<TtsRenderResult> SynthesizeAsync(TtsRenderRequest request, CancellationToken cancellationToken)
    {
        using var response = await TtsRuntimeClient.SynthesizeAsync(settings.Endpoint!, request, cancellationToken).ConfigureAwait(false);
        CheckStatus(response);
        var media = response.Content.Headers.ContentType?.MediaType;
        if (!string.Equals(media, "audio/wav", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(media, "audio/x-wav", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Expected PCM WAV audio.");

        string? Header(string field) => TtsRuntimeClient.Header(response, "X-Tts-" + field);
        var fallback = Header("Used-Fallback") switch
        {
            null => (bool?)null, "true" => true, "false" => false,
            _ => throw new InvalidDataException("Invalid fallback status.")
        };
        var wave = await TtsRuntimeClient.ReadBytesAsync(response, TtsRuntimeClient.MaxWaveBytes, cancellationToken).ConfigureAwait(false);
        return new(wave, Header("Engine"), Header("Voice"), Header("Model-Id"), Header("Model-Revision"),
            Header("Preset-Id"), Header("Preset-Revision"), Header("Dictionary-Revision"), fallback, Header("Fallback-Reason"));
    }

    private static void CheckStatus(HttpResponseMessage response)
    {
        if (response.IsSuccessStatusCode) return;
        var issue = TtsProvider.HttpIssue(response);
        throw new TtsEngineException(issue.Code, issue.Message);
    }
}
