namespace Apps.GoogleDrive.Polling.Models.Memory;

public class DateMemory
{
    public DateTime LastInteractionDate { get; set; }

    public string? TrackedFolderScope { get; set; }

    public List<string>? KnownFileIds { get; set; }
}