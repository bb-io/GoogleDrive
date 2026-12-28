using System.Net;
using System.Text;
using System.Web;
using Newtonsoft.Json;

namespace GoogleDriveTests.Base;

public record FakeDriveFile(string Id, string Name, string ParentId, DateTime CreatedTime, string MimeType = "text/plain");

public class FakeDriveHandler : HttpMessageHandler
{
    public const string FolderMimeType = "application/vnd.google-apps.folder";
    private const string DriveDateFormat = "yyyy-MM-dd'T'HH':'mm':'ss.fff'Z'";

    public List<FakeDriveFile> Files { get; } = [];

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var query = HttpUtility.ParseQueryString(request.RequestUri!.Query)["q"] ?? string.Empty;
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

        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonConvert.SerializeObject(new { files }), Encoding.UTF8, "application/json")
        });
    }
}
