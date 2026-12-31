using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Web;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace GoogleDriveTests.Base;

public record FakeDriveFile(string Id, string Name, string ParentId, DateTime CreatedTime, string MimeType = "text/plain");

public record FakeDriveMove(string ItemId, string FromFolderId, string ToFolderId, DateTime Time);

public class FakeDriveHandler : HttpMessageHandler
{
    public const string FolderMimeType = "application/vnd.google-apps.folder";
    private const string DriveDateFormat = "yyyy-MM-dd'T'HH':'mm':'ss.fff'Z'";
    private const string ActivityApiHost = "driveactivity.googleapis.com";

    public List<FakeDriveFile> Files { get; } = [];

    public List<FakeDriveMove> Moves { get; } = [];

    public List<string> QueriedAncestorNames { get; } = [];

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var response = request.RequestUri!.Host == ActivityApiHost
            ? FindMoves(JObject.Parse(await ReadBodyAsync(request.Content!, cancellationToken)))
            : FindFiles(request.RequestUri);

        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonConvert.SerializeObject(response), Encoding.UTF8, "application/json")
        };
    }

    private object FindFiles(Uri requestUri)
    {
        var query = HttpUtility.ParseQueryString(requestUri.Query)["q"] ?? string.Empty;
        var foldersOnly = query.Contains($"mimeType = '{FolderMimeType}'");

        var files = Files
            .Where(file => query.Contains($"'{file.ParentId}' in parents"))
            .Where(file => !foldersOnly || file.MimeType == FolderMimeType)
            .Select(file => new
            {
                id = file.Id,
                name = file.Name,
                parents = new[] { file.ParentId },
                createdTime = file.CreatedTime.ToString(DriveDateFormat),
                modifiedTime = file.CreatedTime.ToString(DriveDateFormat),
                mimeType = file.MimeType
            });

        return new { files };
    }

    private object FindMoves(JObject query)
    {
        QueriedAncestorNames.Add(query.Value<string>("ancestorName")!);

        var filter = Regex.Match(
            query.Value<string>("filter")!,
            @"^time > (\d+) AND time <= (\d+) AND detail\.action_detail_case:MOVE$");
        Assert.IsTrue(filter.Success, "Unexpected activity filter");

        var after = long.Parse(filter.Groups[1].Value);
        var until = long.Parse(filter.Groups[2].Value);
        var matchingMoves = Moves
            .Where(move => new DateTimeOffset(move.Time).ToUnixTimeMilliseconds() is var time && time > after && time <= until)
            .ToList();

        var pageIndex = int.Parse(query.Value<string>("pageToken") ?? "0");
        var nextPageToken = pageIndex + 1 < matchingMoves.Count ? (pageIndex + 1).ToString() : null;

        return new { activities = matchingMoves.Skip(pageIndex).Take(1).Select(ToActivity), nextPageToken };
    }

    private static object ToActivity(FakeDriveMove move)
    {
        var moveDetail = new
        {
            move = new
            {
                addedParents = new[] { ToTarget(move.ToFolderId) },
                removedParents = new[] { ToTarget(move.FromFolderId) }
            }
        };

        return new
        {
            primaryActionDetail = moveDetail,
            actions = new[] { new { detail = moveDetail } },
            targets = new[] { ToTarget(move.ItemId) },
            timestamp = move.Time.ToString(DriveDateFormat)
        };
    }

    private static object ToTarget(string itemId) => new { driveItem = new { name = $"items/{itemId}" } };

    private static async Task<string> ReadBodyAsync(HttpContent content, CancellationToken cancellationToken)
    {
        var body = await content.ReadAsStreamAsync(cancellationToken);
        var isCompressed = content.Headers.ContentEncoding.Contains("gzip");
        using var reader = new StreamReader(isCompressed ? new GZipStream(body, CompressionMode.Decompress) : body);

        return await reader.ReadToEndAsync(cancellationToken);
    }
}
