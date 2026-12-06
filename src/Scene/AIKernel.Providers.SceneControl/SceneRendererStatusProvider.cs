using System.Collections.Immutable;
using AIKernel.Contracts.SceneControl;

namespace AIKernel.Providers.SceneControl;

/// <summary>Retains the last authenticated report for a host-bound renderer connection.</summary>
public sealed class SceneRendererStatusProvider : ISceneRendererStatusProvider
{
    private readonly string rendererId, sceneId;
    private readonly Func<string?> connection;
    private readonly Func<bool> mayReport, mayRead;
    private readonly TimeProvider clock;
    private readonly TimeSpan freshness;
    private readonly object gate = new();
    private SceneRendererReport? last;
    private DateTimeOffset received;

    /// <summary>The host authenticates both callers and the active connection ID; connection IDs must not be reused.</summary>
    public SceneRendererStatusProvider(string rendererId, string sceneId, Func<string?> currentConnection,
        Func<bool> mayReport, Func<bool> mayRead, TimeSpan freshness, TimeProvider? clock = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rendererId);
        ArgumentException.ThrowIfNullOrWhiteSpace(sceneId);
        if (freshness <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(freshness));
        this.rendererId = rendererId; this.sceneId = sceneId;
        connection = currentConnection ?? throw new ArgumentNullException(nameof(currentConnection));
        this.mayReport = mayReport ?? throw new ArgumentNullException(nameof(mayReport));
        this.mayRead = mayRead ?? throw new ArgumentNullException(nameof(mayRead));
        this.freshness = freshness; this.clock = clock ?? TimeProvider.System;
    }

    private static ValueTask<SceneResult<SceneRendererObservation>> Refuse(SceneFailure reason) =>
        ValueTask.FromResult<SceneResult<SceneRendererObservation>>(new SceneResult<SceneRendererObservation>.Refused(reason));

    private ValueTask<SceneResult<SceneRendererObservation>> Observation(string? active)
    {
        var observation = last is null || last.ConnectionId != active
            ? new SceneRendererObservation(SceneObservationFreshness.Missing, null, null)
            : new SceneRendererObservation(clock.GetUtcNow() - received <= freshness ? SceneObservationFreshness.Current
                : SceneObservationFreshness.Stale, received, last);
        return ValueTask.FromResult<SceneResult<SceneRendererObservation>>(new SceneResult<SceneRendererObservation>.Succeeded(observation));
    }

    /// <inheritdoc/>
    public ValueTask<SceneResult<SceneRendererObservation>> ObserveAsync(SceneRendererReport report, CancellationToken cancellationToken = default)
    {
        lock (gate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!mayReport()) return Refuse(SceneFailure.PolicyDenied);
            if (report is null || string.IsNullOrWhiteSpace(report.AppliedRevision) || report.Sequence < 0
                || string.IsNullOrWhiteSpace(report.ConnectionId) || report.AppliedAssets is null
                || report.SupportedChannels is null || report.DiagnosticCodes is null
                || report.AppliedAssets.Any(p => string.IsNullOrWhiteSpace(p.Key) || p.Value is null
                    || string.IsNullOrWhiteSpace(p.Value.AssetId) || string.IsNullOrWhiteSpace(p.Value.Version)
                    || string.IsNullOrWhiteSpace(p.Value.SourceId))) return Refuse(SceneFailure.InvalidInput);
            var active = connection();
            if (report.SceneId != sceneId || report.RendererId != rendererId || report.ConnectionId != active)
                return Refuse(SceneFailure.PolicyDenied);
            if (last?.ConnectionId == active && last is not null && report.Sequence <= last.Sequence)
                return Refuse(SceneFailure.StaleRevision);
            last = report with { AppliedAssets = report.AppliedAssets.ToImmutableDictionary(StringComparer.Ordinal),
                SupportedChannels = report.SupportedChannels.ToImmutableArray(), DiagnosticCodes = report.DiagnosticCodes.ToImmutableArray() };
            received = clock.GetUtcNow();
            return Observation(active);
        }
    }

    /// <inheritdoc/>
    public ValueTask<SceneResult<SceneRendererObservation>> GetAsync(string rendererId, string sceneId, CancellationToken cancellationToken = default)
    {
        lock (gate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!mayRead()) return Refuse(SceneFailure.PolicyDenied);
            return this.rendererId == rendererId && this.sceneId == sceneId ? Observation(connection()) : Refuse(SceneFailure.NotFound);
        }
    }
}
