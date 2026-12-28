using Apps.GoogleDrive.Helper;
using Apps.GoogleDrive.Invocables;
using Apps.GoogleDrive.Models.Storage.Responses;
using Apps.GoogleDrive.Polling.Models;
using Apps.GoogleDrive.Polling.Models.Memory;
using Apps.GoogleDrive.Utils;
using Blackbird.Applications.Sdk.Common.Invocation;
using Blackbird.Applications.Sdk.Common.Polling;
using Blackbird.Applications.SDK.Blueprints;
using System.Diagnostics;
using File = Google.Apis.Drive.v3.Data.File;
using FileInfo = Apps.GoogleDrive.Models.Storage.Responses.FileInfo;

namespace Apps.GoogleDrive.Polling;

[PollingEventList("Files")]
public class PollingList(InvocationContext invocationContext) : DriveInvocable(invocationContext)
{
    private const int ParentIdsPerQuery = 20;
    private const double DefaultMaxSubfolderLevel = 2;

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
        var folderFiles = (await GetFolderFilesAsync(filter.FolderId, filter.IncludeSubfolders, filter.MaxSubfolderLevel))
            .Where(file => !(file.CreatedTimeDateTimeOffset > pollingStartedAt))
            .ToList();

        var folderScope = GetFolderScope(filter);
        var newFiles = SelectNewFiles(folderFiles, memory, folderScope)
            .Where(file => MatchesNameAndMimeType(file, filter.FileNameContains, filter.MimeType))
            .ToList();

        InvocationContext.Logger?.LogInformation(
            $"OnFileCreated polling with moved files: Memory={memory?.LastInteractionDate:O}, FilesInFolder={folderFiles.Count}, Matched={newFiles.Count}",
            null);

        var response = newFiles.Count != 0
            ? CreateSuccessResponse(newFiles, pollingStartedAt)
            : CreateEmptyResponse(pollingStartedAt);

        response.Memory!.TrackedFolderScope = folderScope;
        response.Memory.KnownFileIds = folderFiles.Select(file => file.Id).ToList();

        return response;
    }

    private static IEnumerable<File> SelectNewFiles(List<File> folderFiles, DateMemory? memory, string folderScope)
    {
        if (memory is null)
            return [];

        if (memory.TrackedFolderScope != folderScope)
            return folderFiles.Where(file => file.CreatedTimeDateTimeOffset > memory.LastInteractionDate.ToUniversalTime());

        return folderFiles.ExceptBy(memory.KnownFileIds ?? [], file => file.Id);
    }

    private static string GetFolderScope(OnFileCreatedRequest filter)
    {
        return filter.IncludeSubfolders == true
            ? FormattableString.Invariant($"{filter.FolderId}|{filter.MaxSubfolderLevel ?? DefaultMaxSubfolderLevel}")
            : filter.FolderId;
    }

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
        var files = await GetFolderFilesAsync(folderId, includeSubfolders, maxLevel);
        var lastInteractionUtc = lastInteractionDate.ToUniversalTime();
        var lastInteractionUpperBoundUtc = lastInteractionUpperBound?.ToUniversalTime();

        return files
            .Where(file => GetDateValue(file, dateField) is { } dateValue
                && dateValue > lastInteractionUtc
                && (lastInteractionUpperBoundUtc is null || dateValue <= lastInteractionUpperBoundUtc.Value))
            .Where(file => MatchesNameAndMimeType(file, fileNameContains, mimeTypeFilter))
            .ToList();
    }

    private async Task<List<File>> GetFolderFilesAsync(string? folderId, bool? includeSubfolders, double? maxLevel)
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
