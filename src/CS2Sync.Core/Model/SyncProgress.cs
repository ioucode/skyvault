namespace CS2Sync.Core.Model;

public sealed record SyncProgress(string Stage, long Done, long Total, string? Item = null);
