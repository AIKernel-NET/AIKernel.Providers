using System.Text.Json;

namespace AIKernel.Providers.Svs;

internal static class SvsRegistration
{
    internal static bool HasReviewedTerms(SvsSinger singer)
    {
        if ((!singer.DevelopmentApproved && !singer.CommercialApproved) || string.IsNullOrWhiteSpace(singer.LicenseRecord)
            || !Path.IsPathFullyQualified(singer.LicenseRecord)) return false;
        try
        {
            using var file = File.OpenRead(singer.LicenseRecord);
            if (file.Length is 0 or > 32768) return false;
            using var document = JsonDocument.Parse(file);
            var record = document.RootElement;
            return record.GetProperty("state").GetString() == "reviewed"
                && record.GetProperty("singer_id").GetString() == singer.Id
                && record.GetProperty("revision").GetString() == singer.Revision
                && record.GetProperty("manifest_sha256").GetString() == singer.ManifestSha256
                && (!singer.DevelopmentApproved || record.GetProperty("development").GetBoolean())
                && (!singer.CommercialApproved || record.GetProperty("commercial").GetBoolean())
                && new[] { "weights", "dictionary", "vocoder" }.All(k =>
                    !string.IsNullOrWhiteSpace(record.GetProperty("evidence").GetProperty(k).GetString()));
        }
        catch (Exception error) when (error is IOException or JsonException or InvalidOperationException
            or KeyNotFoundException or UnauthorizedAccessException) { return false; }
    }
}
