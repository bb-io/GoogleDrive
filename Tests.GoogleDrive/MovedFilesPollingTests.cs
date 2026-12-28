using Apps.GoogleDrive.Models.Storage.Responses;
using Apps.GoogleDrive.Polling;
using Apps.GoogleDrive.Polling.Models;
using Apps.GoogleDrive.Polling.Models.Memory;
using Blackbird.Applications.Sdk.Common.Authentication;
using Blackbird.Applications.Sdk.Common.Invocation;
using Blackbird.Applications.Sdk.Common.Polling;
using GoogleDriveTests.Base;
using Newtonsoft.Json;

namespace Tests.GoogleDrive;

[TestClass]
public class MovedFilesPollingTests
{
    private const string WatchedFolderId = "watched-folder";
    private const string OtherFolderId = "other-folder";

    private static readonly DateTime LongAgo = DateTime.UtcNow.AddMonths(-1);

    private readonly FakeDriveHandler _drive = new();

    [TestMethod]
    public async Task OnFileCreated_FileMovedIntoEmptyFolder_TriggersOnce()
    {
        _drive.Files.Add(new("moved", "moved.txt", OtherFolderId, LongAgo));
        var filter = CreateFilter();

        var baseline = await PollAsync(null, filter);
        MoveFile("moved", WatchedFolderId);
        var afterMove = await PollAsync(baseline.Memory, filter);
        var nextPoll = await PollAsync(afterMove.Memory, filter);

        Assert.IsFalse(baseline.FlyBird);
        AssertTriggeredFor(afterMove, "moved");
        Assert.IsFalse(nextPoll.FlyBird);
    }

    [TestMethod]
    public async Task OnFileCreated_FileMovedIntoSubfolder_Triggers()
    {
        _drive.Files.Add(new("subfolder", "Subfolder", WatchedFolderId, LongAgo, FakeDriveHandler.FolderMimeType));
        _drive.Files.Add(new("moved", "moved.txt", OtherFolderId, LongAgo));
        var filter = CreateFilter();
        filter.IncludeSubfolders = true;

        var baseline = await PollAsync(null, filter);
        MoveFile("moved", "subfolder");
        var afterMove = await PollAsync(baseline.Memory, filter);

        AssertTriggeredFor(afterMove, "moved");
    }

    [TestMethod]
    public async Task OnFileCreated_ExistingFilesInFolder_DoNotTrigger()
    {
        _drive.Files.Add(new("existing", "existing.txt", WatchedFolderId, LongAgo));
        var filter = CreateFilter();

        var baseline = await PollAsync(null, filter);
        var nextPoll = await PollAsync(baseline.Memory, filter);

        Assert.IsFalse(baseline.FlyBird);
        Assert.IsFalse(nextPoll.FlyBird);
    }

    [TestMethod]
    public async Task OnFileCreated_OptionEnabledOnRunningBird_TriggersOnlyForCreatedFiles()
    {
        _drive.Files.Add(new("existing", "existing.txt", WatchedFolderId, LongAgo));
        _drive.Files.Add(new("created", "created.txt", WatchedFolderId, DateTime.UtcNow.AddMinutes(-1)));
        var memory = new DateMemory { LastInteractionDate = DateTime.UtcNow.AddMinutes(-5) };

        var firstPoll = await PollAsync(memory, CreateFilter());
        var nextPoll = await PollAsync(firstPoll.Memory, CreateFilter());

        AssertTriggeredFor(firstPoll, "created");
        Assert.IsFalse(nextPoll.FlyBird);
    }

    [TestMethod]
    public async Task OnFileCreated_FolderChanged_DoesNotTriggerForExistingFiles()
    {
        _drive.Files.Add(new("existing", "existing.txt", OtherFolderId, LongAgo));

        var baseline = await PollAsync(null, CreateFilter());
        var afterFolderChange = await PollAsync(baseline.Memory, CreateFilter(OtherFolderId));

        Assert.IsFalse(afterFolderChange.FlyBird);
    }

    [TestMethod]
    public async Task OnFileCreated_FileCreatedWhilePolling_TriggersOnceOnNextPoll()
    {
        var filter = CreateFilter();
        var baseline = await PollAsync(null, filter);

        _drive.Files.Add(new("created", "created.txt", WatchedFolderId, DateTime.UtcNow.AddMinutes(1)));
        var duringCreation = await PollAsync(baseline.Memory, filter);
        _drive.Files[0] = _drive.Files[0] with { CreatedTime = DateTime.UtcNow };
        var nextPoll = await PollAsync(duringCreation.Memory, filter);
        var lastPoll = await PollAsync(nextPoll.Memory, filter);

        Assert.IsFalse(duringCreation.FlyBird);
        AssertTriggeredFor(nextPoll, "created");
        Assert.IsFalse(lastPoll.FlyBird);
    }

    [TestMethod]
    public async Task OnFileCreated_MovedFiles_RespectNameAndMimeTypeFilters()
    {
        _drive.Files.Add(new("match", "Report.pdf", OtherFolderId, LongAgo, "application/pdf"));
        _drive.Files.Add(new("wrong-name", "Invoice.pdf", OtherFolderId, LongAgo, "application/pdf"));
        _drive.Files.Add(new("wrong-type", "Report.txt", OtherFolderId, LongAgo));
        var filter = CreateFilter();
        filter.FileNameContains = "report";
        filter.MimeType = "application/pdf";

        var baseline = await PollAsync(null, filter);
        MoveFile("match", WatchedFolderId);
        MoveFile("wrong-name", WatchedFolderId);
        MoveFile("wrong-type", WatchedFolderId);
        var afterMove = await PollAsync(baseline.Memory, filter);

        AssertTriggeredFor(afterMove, "match");
    }

    [TestMethod]
    public async Task OnFileCreated_OptionDisabled_IgnoresMovedFiles()
    {
        _drive.Files.Add(new("moved", "moved.txt", OtherFolderId, LongAgo));
        var filter = CreateFilter();
        filter.IncludeMovedFiles = null;

        var baseline = await PollAsync(null, filter);
        MoveFile("moved", WatchedFolderId);
        var afterMove = await PollAsync(baseline.Memory, filter);

        Assert.IsFalse(afterMove.FlyBird);
        Assert.IsNull(afterMove.Memory!.KnownFileIds);
    }

    private static OnFileCreatedRequest CreateFilter(string folderId = WatchedFolderId) => new()
    {
        FolderId = folderId,
        IncludeMovedFiles = true
    };

    private void MoveFile(string fileId, string folderId)
    {
        var index = _drive.Files.FindIndex(file => file.Id == fileId);
        _drive.Files[index] = _drive.Files[index] with { ParentId = folderId };
    }

    private Task<PollingEventResponse<DateMemory, SearchFilesResponse>> PollAsync(
        DateMemory? memory,
        OnFileCreatedRequest filter)
    {
        var polling = new PollingList(new InvocationContext
        {
            AuthenticationCredentialsProviders = [new AuthenticationCredentialsProvider("access_token", "fake-token")]
        });
        polling.Client.HttpClient.MessageHandler.InnerHandler = _drive;

        return polling.OnFileCreated(
            new PollingEventRequest<DateMemory> { Memory = RestoreMemory(memory), PollingTime = DateTime.UtcNow },
            filter);
    }

    private static DateMemory? RestoreMemory(DateMemory? memory)
    {
        var restored = JsonConvert.DeserializeObject<DateMemory>(JsonConvert.SerializeObject(memory));

        if (restored?.KnownFileIds?.Count == 0)
            restored.KnownFileIds = null;

        return restored;
    }

    private static void AssertTriggeredFor(
        PollingEventResponse<DateMemory, SearchFilesResponse> response,
        params string[] fileIds)
    {
        Assert.IsTrue(response.FlyBird);
        CollectionAssert.AreEquivalent(fileIds, response.Result!.Files.Select(file => file.Id).ToArray());
    }
}
