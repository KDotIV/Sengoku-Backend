namespace SengokuProvider.Library.Services.Common;

/// <summary>A read returned an incomplete capture. No partial page may be persisted.</summary>
public sealed class IncompleteIntakeException(string message) : InvalidOperationException(message);

/// <summary>Current standings have exactly one player owner per entrant.</summary>
public sealed class UnsupportedTeamIntakeException() : NotSupportedException(
    "A team entrant needs review before this bracket can be recorded.");
