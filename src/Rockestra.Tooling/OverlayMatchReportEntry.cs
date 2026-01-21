namespace Rockestra.Tooling;

public readonly record struct OverlayMatchReportEntry(
    string Layer,
    string OverlayId,
    bool Matched,
    string Reason);

