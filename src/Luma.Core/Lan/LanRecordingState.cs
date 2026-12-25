using System.Text.Json;
using Luma.Core.Library;
using Luma.Core.Localization;
using Luma.Core.Session;

namespace Luma.Core.Lan;

public sealed record LanSavedFile(string Id, string Name, bool Verified, string? Warning);

/// <summary>Owned by the recording dispatcher. A planned path is never a saved result.</summary>
public sealed class LanRecordingState
{
    private bool _priorUnverified;
    private bool _priorFallback;
    public bool EarlierSegmentNeedsAttention => _priorUnverified || _priorFallback;

    public string? RecordingId { get; private set; }
    public string? SaveState { get; private set; }
    public LanSavedFile? LastSaved { get; private set; }

    public bool MatchesStop(JsonElement body) =>
        body.ValueKind != JsonValueKind.Object || !body.TryGetProperty("recordingId", out var requested)
        || (requested.ValueKind == JsonValueKind.String && requested.GetString() == RecordingId);

    public void Begin()
    {
        RecordingId = Guid.NewGuid().ToString("N");
        _priorUnverified = false;
        _priorFallback = false;
        SaveState = null;
        LastSaved = null;
    }

    // Native segments already contribute to RecordingResult. Keep the same semantics for manual rotations.
    public void ObserveSegment(RecordingResult result)
    {
        _priorUnverified |= !result.Verified;
        _priorFallback |= result.MovFallback;
    }

    public void Complete(RecordingResult result)
    {
        if (RecordingId is null) return;
        var path = Path.GetFullPath(result.OutputPath);
        var verified = result.Verified && !_priorUnverified;
        var warning = string.Join(" ", new[]
        {
            result.Status.Warning,
            _priorUnverified ? CoreText.T("stop.segmentReview") : null,
            _priorFallback && !result.MovFallback ? CoreText.T("stop.movFallback") : null
        }.Where(message => !string.IsNullOrWhiteSpace(message)).Distinct());
        LastSaved = new(LibraryCatalog.IdFor(path), Path.GetFileName(path), verified, warning.Length == 0 ? null : warning);
        SaveState = result.MovFallback || _priorFallback ? "movFallback" : verified ? "verified" : "unverified";
    }

    public void Fail()
    {
        // A preview or poster error after saving must not change the recording outcome.
        if (RecordingId is not null && LastSaved is null) SaveState = "failed";
    }
}
