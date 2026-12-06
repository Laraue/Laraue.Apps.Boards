using System.Collections.Concurrent;
using System.Net;

namespace Laraue.Apps.Boards.IntegrationTests.Infrastructure;

/// <summary>
/// Stands in for Telegram's file-download URL in the Telegram test host, serving each file's content by its file
/// id - e.g. a document sent to the bot, whose type is checked by its content. The path GetFile reports is
/// "{fileId}/path" (<see cref="TelegramBotClientMockFactory"/>), so the URL ends with it. A file not in
/// <paramref name="fileContents"/> is a tiny PNG. Every requested file id is added to <paramref name="downloadedFileIds"/>.
/// </summary>
public class FakeTelegramFileContentHttpMessageHandler(
    IReadOnlyDictionary<string, byte[]> fileContents,
    ConcurrentQueue<string> downloadedFileIds)
    : HttpMessageHandler
{
    private static readonly byte[] TinyPng = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNkYPhfDwAChwGA60e6kgAAAABJRU5ErkJggg==");

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = request.RequestUri!.AbsolutePath;
        var filePath = path[..^TelegramBotClientMockFactory.FilePathSuffix.Length];
        var fileId = filePath[(filePath.LastIndexOf('/') + 1)..];
        downloadedFileIds.Enqueue(fileId);

        // Photos and videos aren't registered by the tests: they get a tiny PNG, which moving them to Storage
        // (BRD-413) accepts as an image.
        var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(fileContents.TryGetValue(fileId, out var content) ? content : TinyPng),
        };

        return Task.FromResult(response);
    }
}
