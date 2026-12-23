namespace Moav.Contracts.Errors;

public static class HistoryErrors
{
    public const string Disabled = "HISTORY_DISABLED";
    public const string Unavailable = "HISTORY_UNAVAILABLE";
    public const string Pending = "PARENT_PENDING";
    public const string Expired = "PARENT_EXPIRED";
    public const string Unknown = "PARENT_UNKNOWN";
    public const string ForeignCheckpoint = "CHECKPOINT_FOREIGN";
    public const string ExpiredCheckpoint = "CHECKPOINT_EXPIRED";
    public const string InvalidCheckpoint = "CHECKPOINT_INVALID";
}
