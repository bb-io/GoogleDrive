using Apps.GoogleDrive.Models.Storage.Responses;
using Apps.GoogleDrive.Polling;
using Apps.GoogleDrive.Polling.Models;
using Apps.GoogleDrive.Polling.Models.Memory;
using Blackbird.Applications.Sdk.Common.Authentication;
using Blackbird.Applications.Sdk.Common.Invocation;
using Blackbird.Applications.Sdk.Common.Polling;
using GoogleDriveTests.Base;

namespace Tests.GoogleDrive;

[TestClass]
public class MovedFilesPollingTests
{
    private const string WatchedFolderId = "watched-folder";
    private const string SubfolderId = "subfolder";
    private const string OtherFolderId = "other-folder";

    private static readonly DateTime LongAgo = DateTime.UtcNow.AddMonths(-1);
    private static readonly DateTime PreviousPoll = DateTime.UtcNow.AddMinutes(-30);
    private static readonly DateTime SincePreviousPoll = DateTime.UtcNow.AddMinutes(-10);

    private readonly FakeDriveHandler _drive = new();

    [TestMethod]
    public async Task OnFileCreated_FileMovedIntoFolder_TriggersOnce()
    {
        AddFile("existing", WatchedFolderId);
        AddFile("moved", WatchedFolderId);
        AddMove("moved", OtherFolderId, WatchedFolderId);

        var afterMove = await PollAsync(CreateMemory(), CreateFilter());
        var nextPoll = await PollAsync(afterMove.Memory, CreateFilter());

        AssertTriggeredFor(afterMove, "moved");
        Assert.IsFalse(nextPoll.FlyBird);
        Assert.AreEqual($"items/{WatchedFolderId}", _drive.QueriedAncestorNames.First());
    }

    [TestMethod]
    public async Task OnFileCreated_SeveralActivityPages_TriggersForAllMovedFiles()
    {
        foreach (var fileId in new[] { "first", "second", "third" })
        {
            AddFile(fileId, WatchedFolderId);
            AddMove(fileId, OtherFolderId, WatchedFolderId);
        }

        var response = await PollAsync(CreateMemory(), CreateFilter());

        AssertTriggeredFor(response, "first", "second", "third");
    }

    [TestMethod]
    public async Task OnFileCreated_FileCreatedAndMovedBetweenPolls_TriggersOnce()
    {
        AddFile("created", WatchedFolderId, createdTime: SincePreviousPoll);
        AddMove("created", OtherFolderId, WatchedFolderId);

        var response = await PollAsync(CreateMemory(), CreateFilter());

        AssertTriggeredFor(response, "created");
    }

    [TestMethod]
    public async Task OnFileCreated_FirstPoll_DoesNotTrigger()
    {
        AddFile("moved", WatchedFolderId);
        AddMove("moved", OtherFolderId, WatchedFolderId);

        var firstPoll = await PollAsync(null, CreateFilter());

        Assert.IsFalse(firstPoll.FlyBird);
        Assert.IsNotNull(firstPoll.Memory);
    }

    [TestMethod]
    public async Task OnFileCreated_VeryRecentMove_IsLeftForNextPoll()
    {
        AddFile("moved", WatchedFolderId);
        AddMove("moved", OtherFolderId, WatchedFolderId, DateTime.UtcNow);

        var response = await PollAsync(CreateMemory(), CreateFilter());

        Assert.IsFalse(response.FlyBird);
        Assert.IsTrue(response.Memory!.LastInteractionDate < _drive.Moves.Single().Time);
        Assert.IsTrue(response.Memory.LastInteractionDate > PreviousPoll);
    }

    [TestMethod]
    public async Task OnFileCreated_PolledAgainImmediately_KeepsLastInteractionDate()
    {
        var memory = new DateMemory { LastInteractionDate = DateTime.UtcNow };

        var response = await PollAsync(memory, CreateFilter());

        Assert.IsFalse(response.FlyBird);
        Assert.AreEqual(memory.LastInteractionDate, response.Memory!.LastInteractionDate);
    }

    [TestMethod]
    public async Task OnFileCreated_FileMovedOutOfFolder_DoesNotTrigger()
    {
        AddFile("moved", OtherFolderId);
        AddMove("moved", WatchedFolderId, OtherFolderId);

        var response = await PollAsync(CreateMemory(), CreateFilter());

        Assert.IsFalse(response.FlyBird);
    }

    [TestMethod]
    public async Task OnFileCreated_FileMovedIntoSubfolder_TriggersOnlyWhenSubfoldersIncluded()
    {
        AddFolder(SubfolderId, WatchedFolderId);
        AddFile("moved", SubfolderId);
        AddMove("moved", OtherFolderId, SubfolderId);

        var withSubfolders = await PollAsync(CreateMemory(), CreateFilter(includeSubfolders: true));
        var withoutSubfolders = await PollAsync(CreateMemory(), CreateFilter());

        AssertTriggeredFor(withSubfolders, "moved");
        Assert.IsFalse(withoutSubfolders.FlyBird);
    }

    [TestMethod]
    public async Task OnFileCreated_FileMovedBetweenWatchedFolders_DoesNotTrigger()
    {
        AddFolder(SubfolderId, WatchedFolderId);
        AddFile("moved", SubfolderId);
        AddMove("moved", WatchedFolderId, SubfolderId);

        var response = await PollAsync(CreateMemory(), CreateFilter(includeSubfolders: true));

        Assert.IsFalse(response.FlyBird);
    }

    [TestMethod]
    public async Task OnFileCreated_FolderMovedIntoFolder_TriggersForItsFiles()
    {
        AddFolder("moved-folder", WatchedFolderId);
        AddFolder("nested-folder", "moved-folder");
        AddFile("existing", WatchedFolderId);
        AddFile("inside", "moved-folder");
        AddFile("nested", "nested-folder");
        AddMove("moved-folder", OtherFolderId, WatchedFolderId);

        var response = await PollAsync(CreateMemory(), CreateFilter(includeSubfolders: true));

        AssertTriggeredFor(response, "inside", "nested");
    }

    [TestMethod]
    public async Task OnFileCreated_WatchedFolderItselfMoved_DoesNotTrigger()
    {
        AddFile("existing", WatchedFolderId);
        AddMove(WatchedFolderId, OtherFolderId, "another-folder");

        var response = await PollAsync(CreateMemory(), CreateFilter());

        Assert.IsFalse(response.FlyBird);
    }

    [TestMethod]
    public async Task OnFileCreated_MovedFiles_RespectNameAndMimeTypeFilters()
    {
        AddMovedFile("match", "Report.pdf", "application/pdf");
        AddMovedFile("wrong-name", "Invoice.pdf", "application/pdf");
        AddMovedFile("wrong-type", "Report.txt", "text/plain");
        var filter = CreateFilter();
        filter.FileNameContains = "report";
        filter.MimeType = "application/pdf";

        var response = await PollAsync(CreateMemory(), filter);

        AssertTriggeredFor(response, "match");
    }

    [TestMethod]
    public async Task OnFileCreated_OptionDisabled_IgnoresMovedFiles()
    {
        AddFile("moved", WatchedFolderId);
        AddMove("moved", OtherFolderId, WatchedFolderId);
        var filter = CreateFilter();
        filter.IncludeMovedFiles = null;

        var response = await PollAsync(CreateMemory(), filter);

        Assert.IsFalse(response.FlyBird);
        Assert.AreEqual(0, _drive.QueriedAncestorNames.Count);
    }

    private static DateMemory CreateMemory() => new() { LastInteractionDate = PreviousPoll };

    private static OnFileCreatedRequest CreateFilter(bool? includeSubfolders = null) => new()
    {
        FolderId = WatchedFolderId,
        IncludeSubfolders = includeSubfolders,
        IncludeMovedFiles = true
    };

    private void AddFile(string id, string folderId, DateTime? createdTime = null) =>
        _drive.Files.Add(new(id, $"{id}.txt", folderId, createdTime ?? LongAgo));

    private void AddFolder(string id, string parentId) =>
        _drive.Files.Add(new(id, id, parentId, LongAgo, FakeDriveHandler.FolderMimeType));

    private void AddMove(string itemId, string fromFolderId, string toFolderId, DateTime? time = null) =>
        _drive.Moves.Add(new(itemId, fromFolderId, toFolderId, time ?? SincePreviousPoll));

    private void AddMovedFile(string id, string name, string mimeType)
    {
        _drive.Files.Add(new(id, name, WatchedFolderId, LongAgo, mimeType));
        AddMove(id, OtherFolderId, WatchedFolderId);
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
        polling.ActivityClient.HttpClient.MessageHandler.InnerHandler = _drive;

        return polling.OnFileCreated(
            new PollingEventRequest<DateMemory> { Memory = memory, PollingTime = DateTime.UtcNow },
            filter);
    }

    private static void AssertTriggeredFor(
        PollingEventResponse<DateMemory, SearchFilesResponse> response,
        params string[] fileIds)
    {
        Assert.IsTrue(response.FlyBird);
        CollectionAssert.AreEquivalent(fileIds, response.Result!.Files.Select(file => file.Id).ToArray());
    }
}
