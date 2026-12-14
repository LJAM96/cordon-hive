using System.Net;
using System.Net.Http.Headers;

namespace Hive.App.Services;

/// <summary>
/// Streams a file as the raw request body without buffering it, reporting the running byte count. Each instance
/// opens the file afresh, so a request can be rebuilt and retried (e.g. after a token refresh).
/// </summary>
internal sealed class FileUploadContent : HttpContent
{
    private const int BufferSize = 1024 * 1024;
    private readonly string _path;
    private readonly IProgress<long>? _progress;

    public FileUploadContent(string path, IProgress<long>? progress)
    {
        _path = path;
        _progress = progress;
        Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        Headers.ContentLength = new FileInfo(path).Length;
    }

    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
        SerializeToStreamAsync(stream, context, CancellationToken.None);

    protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
    {
        await using var file = new FileStream(
            _path, FileMode.Open, FileAccess.Read, FileShare.Read, BufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var buffer = new byte[BufferSize];
        long sent = 0;
        int read;
        while ((read = await file.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
        {
            await stream.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            sent += read;
            _progress?.Report(sent);
        }
    }

    protected override bool TryComputeLength(out long length)
    {
        length = Headers.ContentLength ?? -1;
        return length >= 0;
    }
}
