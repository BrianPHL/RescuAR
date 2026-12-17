namespace RescuAR.Navigation.Models;

/// <summary>The provider's evidence for floor guidance, separate from route acceptance.</summary>
public enum RouteWalkingLineEvidenceStatus
{
    NotApplicable,
    LocalBundleUnavailable,
    ServerVersionMissing,
    DatasetMismatch,
    InvalidNodeAnnotations,
    Pending,
    DirectedMatchUnavailable,
    NoMappedSegments,
    Matched
}

internal readonly record struct ResolvedWalkingLineEvidence(
    RouteWalkingLineEvidenceStatus Status, RouteSegmentSource?[]? Segments = null);
