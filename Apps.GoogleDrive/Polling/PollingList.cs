using Apps.GoogleDrive.Clients;
using Apps.GoogleDrive.Helper;
using Apps.GoogleDrive.Invocables;
using Apps.GoogleDrive.Models.Storage.Responses;
using Apps.GoogleDrive.Polling.Models;
using Apps.GoogleDrive.Polling.Models.Memory;
using Apps.GoogleDrive.Utils;
using Blackbird.Applications.Sdk.Common.Invocation;
using Blackbird.Applications.Sdk.Common.Polling;
using Blackbird.Applications.SDK.Blueprints;
using Google.Apis.DriveActivity.v2.Data;
using System.Diagnostics;
using File = Google.Apis.Drive.v3.Data.File;
using FileInfo = Apps.GoogleDrive.Models.Storage.Responses.FileInfo;

namespace Apps.GoogleDrive.Polling;

[PollingEventList("Files")]
public class PollingList(InvocationContext invocationContext) : DriveInvocable(invocationContext)
{
    private const int ParentIdsPerQuery = 20;
    private const double DefaultMaxSubfolderLevel = 2;
    private const string ActivityItemPrefix = "items/";
    private static readonly TimeSpan ActivityIndexingDelay = TimeSpan.FromMinutes(2);

    public GoogleDriveActivityClient ActivityClient { get; } = new(invocationContext.AuthenticationCredentialsProviders);

    [PollingEvent("On files deleted in shared drives", "On files deleted in shared drives")]
    public Task<PollingEventResponse<DateMemory, SearchFilesResponse>> OnFilesDeleted(
        PollingEventRequest<DateMemory> request) => HandleFilesPolling(request,
        x => x.TrashedTimeDateTimeOffset?.UtcDateTime > request.Memory?.LastInteractionDate);

    [BlueprintEventDefinition(BlueprintEvent.FilesCreatedOrUpdated)]
    [PollingEvent("On files created", "On files created in a specified folder")]
    public async Task<PollingEventResponse<DateMemory, SearchFilesResponse>> OnFileCreated(
        PollingEventRequest<DateMemory> request,
        [PollingEventParameter] OnFileCreatedRequest filter)
    {
        var pollingStartedAt = DateTime.UtcNow;
        InvocationContext.Logger?.LogInformation($"Polling started at {pollingStartedAt:O}", null);

        if (filter.IncludeMovedFiles == true)
            return await PollCreatedOrMovedFilesAsync(request.Memory, filter, pollingStartedAt);

        if (request.Memory is null) return CreateEmptyResponse(pollingStartedAt);

        var stopwatch = Stopwatch.StartNew();
        var items = await GetFilesWithSubfoldersAsync(
            request.Memory.LastInteractionDate,
            filter.FolderId,
            filter.IncludeSubfolders,
            filter.MaxSubfolderLevel,
            filter.FileNameContains,
            filter.MimeType,
            "createdTime",
            pollingStartedAt
        );

        InvocationContext.Logger?.LogInformation(
            "OnFileCreated polling: Memory=" + request.Memory.LastInteractionDate.ToString("O")
            + ", Matched=" + items.Count
            + ", DurationMs=" + stopwatch.ElapsedMilliseconds,
            null);

        return items.Count != 0
            ? CreateSuccessResponse(items, pollingStartedAt)
            : CreateEmptyResponse(pollingStartedAt);
    }

    [PollingEvent("On files updated", "On files updated in a specified folder")]
    public async Task<PollingEventResponse<DateMemory, SearchFilesResponse>> OnFileUpdated(
        [PollingEventParameter] OnFileUpdateRequest filter,
        PollingEventRequest<DateMemory> request)
    {
        if (request.Memory is null) return CreateEmptyResponse();

        var items = await GetFilesWithSubfoldersAsync(
            request.Memory.LastInteractionDate,
            filter.FolderId,
            filter.IncludeSubfolders,
            filter.MaxSubfolderLevel, 
            fileNameContains: null,
            mimeTypeFilter: null,
            dateField: "modifiedTime"
        );

        if (!string.IsNullOrEmpty(filter.FileId))
            items = items.Where(x => x.Id == filter.FileId).ToList();

        return items.Count != 0 ? CreateSuccessResponse(items) : CreateEmptyResponse();
    }

    private async Task<PollingEventResponse<DateMemory, SearchFilesResponse>> PollCreatedOrMovedFilesAsync(
        DateMemory? memory,
        OnFileCreatedRequest filter,
        DateTime pollingStartedAt)
    {
        if (memory is null) return CreateEmptyResponse(pollingStartedAt);

        var windowStart = memory.LastInteractionDate.ToUniversalTime();
        var windowEnd = pollingStartedAt - ActivityIndexingDelay;
        if (windowEnd <= windowStart) return CreateEmptyResponse(memory.LastInteractionDate);

        var folderIds = await GetFolderIdsAsync(filter.FolderId, filter.IncludeSubfolders, filter.MaxSubfolderLevel);
        var folderFiles = await GetFilesInFoldersAsync(folderIds);
        var movedItemIds = await GetMovedItemIdsAsync(filter, folderIds, windowStart, windowEnd);

        var newFiles = folderFiles
            .Where(file => IsCreatedWithin(file, windowStart, windowEnd) || IsMoved(file, movedItemIds))
            .Where(file => MatchesNameAndMimeType(file, filter.FileNameContains, filter.MimeType))
            .ToList();

        InvocationContext.Logger?.LogInformation(
            $"OnFileCreated polling with moved files: WindowStart={windowStart:O}, WindowEnd={windowEnd:O}, MovedItems={movedItemIds.Count}, Matched={newFiles.Count}",
            null);

        return newFiles.Count != 0
            ? CreateSuccessResponse(newFiles, windowEnd)
            : CreateEmptyResponse(windowEnd);
    }

    private static bool IsCreatedWithin(File file, DateTime windowStart, DateTime windowEnd) =>
        file.CreatedTimeDateTimeOffset > windowStart && file.CreatedTimeDateTimeOffset <= windowEnd;

    private static bool IsMoved(File file, HashSet<string> movedItemIds) =>
        movedItemIds.Contains(file.Id) || file.Parents?.Any(movedItemIds.Contains) == true;

    private async Task<HashSet<string>> GetMovedItemIdsAsync(
        OnFileCreatedRequest filter,
        List<string> folderIds,
        DateTime windowStart,
        DateTime windowEnd)
    {
        var activities = await GetMoveActivitiesAsync(filter.FolderId, windowStart, windowEnd);
        var movedItemIds = activities
            .SelectMany(activity => GetItemIdsMovedFromOutside(activity, folderIds))
            .Where(itemId => itemId != filter.FolderId)
            .ToHashSet();

        var maxSubfolderLevel = filter.MaxSubfolderLevel ?? DefaultMaxSubfolderLevel;
        foreach (var movedFolderId in movedItemIds.Intersect(folderIds).ToList())
            movedItemIds.UnionWith(await FolderHelper.GetAllSubfolderIds(this, movedFolderId, maxSubfolderLevel));

        return movedItemIds;
    }

    private async Task<List<DriveActivity>> GetMoveActivitiesAsync(string rootFolderId, DateTime windowStart, DateTime windowEnd)
    {
        var activities = new List<DriveActivity>();
        var query = new QueryDriveActivityRequest
        {
            AncestorName = ActivityItemPrefix + rootFolderId,
            Filter = $"time > {ToUnixMilliseconds(windowStart)} AND time <= {ToUnixMilliseconds(windowEnd)} AND detail.action_detail_case:MOVE"
        };

        do
        {
            var response = await ExecuteWithErrorHandlingAsync(() =>
                RetryHandler.ExecuteAsync(() => ActivityClient.Activity.Query(query).ExecuteAsync()));

            activities.AddRange(response.Activities ?? []);
            query.PageToken = response.NextPageToken;
        } while (!string.IsNullOrEmpty(query.PageToken));

        return activities;
    }

    private static IEnumerable<string> GetItemIdsMovedFromOutside(DriveActivity activity, List<string> folderIds)
    {
        return (activity.Actions ?? [])
            .Where(action => action.Detail?.Move is { } move && !IsMovedFromAny(move, folderIds))
            .SelectMany(action => action.Target is null ? activity.Targets ?? [] : [action.Target])
            .Where(target => target.DriveItem?.Name is not null)
            .Select(target => ToItemId(target.DriveItem.Name));
    }

    private static bool IsMovedFromAny(Move move, List<string> folderIds) =>
        move.RemovedParents?.Any(parent => parent.DriveItem?.Name is { } name && folderIds.Contains(ToItemId(name))) == true;

    private static string ToItemId(string activityItemName) => activityItemName[ActivityItemPrefix.Length..];

    private static long ToUnixMilliseconds(DateTime utcDate) => new DateTimeOffset(utcDate).ToUnixTimeMilliseconds();

    private async Task<PollingEventResponse<DateMemory, SearchFilesResponse>> HandleFilesPolling(
        PollingEventRequest<DateMemory> request, Func<File, bool> filter)
    {
        if (request.Memory is null)
        {
            return new()
            {
                FlyBird = false,
                Memory = new()
                {
                    LastInteractionDate = DateTime.UtcNow
                }
            };
        }

        var items = (await GetAllFilesAsync())
            .Where(filter)
            .ToArray();

        if (!items.Any())
        {
            return new()
            {
                FlyBird = false,
                Memory = new()
                {
                    LastInteractionDate = DateTime.UtcNow
                }
            };
        }

        return new()
        {
            FlyBird = true,
            Result = new()
            {
                Files = items.Select(x => new FileInfo(x)).ToList(),
                TotalCount = items.Length
            },
            Memory = new()
            {
                LastInteractionDate = DateTime.UtcNow
            }
        };
    }

    private async Task<List<File>> GetFilesWithSubfoldersAsync(
        DateTime lastInteractionDate, 
        string? folderId, 
        bool? includeSubfolders,
        double? maxLevel, 
        string? fileNameContains, 
        string? mimeTypeFilter, 
        string dateField,
        DateTime? lastInteractionUpperBound = null)
    {
        var folderIds = await GetFolderIdsAsync(folderId, includeSubfolders, maxLevel);
        var files = await GetFilesInFoldersAsync(folderIds);
        var lastInteractionUtc = lastInteractionDate.ToUniversalTime();
        var lastInteractionUpperBoundUtc = lastInteractionUpperBound?.ToUniversalTime();

        return files
            .Where(file => GetDateValue(file, dateField) is { } dateValue
                && dateValue > lastInteractionUtc
                && (lastInteractionUpperBoundUtc is null || dateValue <= lastInteractionUpperBoundUtc.Value))
            .Where(file => MatchesNameAndMimeType(file, fileNameContains, mimeTypeFilter))
            .ToList();
    }

    private async Task<List<string>> GetFolderIdsAsync(string? folderId, bool? includeSubfolders, double? maxLevel)
    {
        var folderIds = new List<string>();

        if (!string.IsNullOrEmpty(folderId))
        {
            folderIds.Add(folderId);

            if (includeSubfolders == true)
            {
                var effectiveMaxLevel = maxLevel ?? DefaultMaxSubfolderLevel;
                var subfolders = await FolderHelper.GetAllSubfolderIds(this, folderId, effectiveMaxLevel);
                folderIds.AddRange(subfolders);
            }
        }

        return folderIds;
    }

    private async Task<List<File>> GetFilesInFoldersAsync(List<string> folderIds)
    {
        var files = new List<File>();

        if (folderIds.Count == 0)
        {
            files.AddRange(await SearchFilesAsync("trashed = false"));
        }
        else
        {
            foreach (var folderIdBatch in folderIds.Distinct().Chunk(ParentIdsPerQuery))
            {
                var parentQuery = string.Join(" or ", folderIdBatch.Select(id => $"'{EscapeDriveQueryValue(id)}' in parents"));
                var query = $"({parentQuery}) and trashed = false";
                files.AddRange(await SearchFilesAsync(query));
            }
        }

        return files
            .DistinctBy(file => file.Id)
            .Where(file => file.MimeType != "application/vnd.google-apps.folder")
            .ToList();
    }

    private static bool MatchesNameAndMimeType(File file, string? fileNameContains, string? mimeTypeFilter)
    {
        var matchesName = string.IsNullOrWhiteSpace(fileNameContains)
            || file.Name.Contains(fileNameContains.Trim(), StringComparison.OrdinalIgnoreCase);
        var matchesMimeType = string.IsNullOrWhiteSpace(mimeTypeFilter)
            || string.Equals(file.MimeType, mimeTypeFilter.Trim(), StringComparison.OrdinalIgnoreCase);

        return matchesName && matchesMimeType;
    }

    private static DateTime? GetDateValue(File file, string dateField)
    {
        return dateField switch
        {
            "createdTime" => file.CreatedTimeDateTimeOffset?.UtcDateTime,
            "modifiedTime" => file.ModifiedTimeDateTimeOffset?.UtcDateTime,
            _ => throw new ArgumentOutOfRangeException(nameof(dateField), dateField, "Unsupported date field")
        };
    }

    private static string EscapeDriveQueryValue(string value) => value.Replace("\\", "\\\\").Replace("'", "\\'");

    private async Task<List<File>> SearchFilesAsync(string query)
    {
        var allFiles = new List<File>();
        var pageToken = (string)null!;

        do
        {
            var request = Client.Files.List();
            request.IncludeItemsFromAllDrives = true;
            request.SupportsAllDrives = true;
            request.Spaces = "drive";
            request.Fields = "nextPageToken, files(id, name, parents, createdTime, trashedTime, trashed, modifiedTime, mimeType, size)";
            request.PageSize = 1000;
            request.PageToken = pageToken;
            request.Q = query;

            var result = await ExecuteWithErrorHandlingAsync(() => RetryHandler.ExecuteAsync(() => request.ExecuteAsync(CancellationToken.None), options: null, ct: CancellationToken.None));

            if (result.Files is { Count: > 0 })
                allFiles.AddRange(result.Files);

            pageToken = result.NextPageToken;

        } while (pageToken != null);

        return allFiles;
    }

    private async Task<List<File>> GetAllFilesAsync()
    {
        var allFiles = new List<File>();
        var pageToken = (string)null!;

        do
        {
            var request = Client.Files.List();
            request.IncludeItemsFromAllDrives = true;
            request.SupportsAllDrives = true;
            request.Fields = "nextPageToken, files(id, name, parents, createdTime, trashedTime, trashed, modifiedTime, mimeType, size)";
            request.PageSize = 100;
            request.PageToken = pageToken;

            var result = await ExecuteWithErrorHandlingAsync(() =>
           RetryHandler.ExecuteAsync(() => request.ExecuteAsync(CancellationToken.None), options: null, ct: CancellationToken.None));
            if (result.Files is { Count: > 0 })
                allFiles.AddRange(result.Files);

            pageToken = result.NextPageToken;
        } while (pageToken != null);

        return allFiles;
    }

    private static PollingEventResponse<DateMemory, SearchFilesResponse> CreateEmptyResponse(
        DateTime? lastInteractionDate = null) => new()
    {
        FlyBird = false,
        Memory = new() { LastInteractionDate = lastInteractionDate ?? DateTime.UtcNow }
    };

    private static PollingEventResponse<DateMemory, SearchFilesResponse> CreateSuccessResponse(
        IEnumerable<File> items,
        DateTime? lastInteractionDate = null)
    {
        var fileArray = items.ToArray();
        return new()
        {
            FlyBird = true,
            Result = new()
            {
                Files = fileArray.Select(x => new FileInfo(x)).ToList(),
                TotalCount = fileArray.Length
            },
            Memory = new() { LastInteractionDate = lastInteractionDate ?? DateTime.UtcNow }
        };
    }
}
