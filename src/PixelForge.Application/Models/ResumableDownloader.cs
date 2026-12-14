using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text.Json;

[assembly: InternalsVisibleTo("PixelForge.Tests.Integration")]
[assembly: InternalsVisibleTo("PixelForge.Tests.Unit")]

namespace PixelForge.Application.Models;

/// <summary>
/// Shared resumable HTTP downloader for model and runtime artifacts. It uses
/// Range requests only when the saved validator still matches the remote file,
/// and restarts safely when the server or file has changed.
/// </summary>
internal static class ResumableDownloader
{
    private sealed record ResumeState(string Url, long ExpectedSize, string? ETag, string? LastModified);

    /// <summary>Upper bound applied when the caller supplies no expected size
    /// (64 GiB): unknown-size downloads still cannot fill the disk without limit.</summary>
    internal const long DefaultUnknownSizeMaxBytes = 64L * 1024 * 1024 * 1024;

    public static async Task DownloadAsync(HttpClient http, string url, string destination,
        long expectedSize, Action<long, long>? progress, CancellationToken cancellationToken,
        long maxBytes = 0)
    {
        if (maxBytes < 0)
            throw new ArgumentOutOfRangeException(nameof(maxBytes), "The maximum download size cannot be negative.");
        if (!IsAllowedDownloadUri(url, out _))
            throw new InvalidOperationException("The download URL must use HTTPS.");
        Directory.CreateDirectory(Path.GetDirectoryName(destination) ?? ".");
        var metadataPath = destination + ".resume.json";
        var existing = File.Exists(destination) ? new FileInfo(destination).Length : 0;
        ResumeState? state = null;
        if (existing > 0 && File.Exists(metadataPath))
        {
            try
            {
                state = JsonSerializer.Deserialize<ResumeState>(await File.ReadAllTextAsync(metadataPath, cancellationToken));
            }
            catch (JsonException)
            {
                state = null;
            }
        }

        var canResume = state is not null &&
                        string.Equals(state.Url, url, StringComparison.Ordinal) &&
                        (expectedSize <= 0 || state.ExpectedSize == expectedSize) &&
                        existing > 0 && existing <= state.ExpectedSize;

        // SDR-09: a resume is only sent with a usable validator. ETag wins;
        // otherwise LastModified must parse strictly as an HTTP-date
        // (RFC 1123) or as the legacy ISO-8601 value written by older builds
        // (normalised back to an HTTP-date). An unparseable stored value is
        // no validator at all, so the download restarts from scratch instead
        // of sending a bare unconditional Range request.
        string? resumeETag = null;
        string? resumeLastModified = null;
        if (canResume)
        {
            if (!string.IsNullOrWhiteSpace(state!.ETag))
                resumeETag = state.ETag;
            else if (!string.IsNullOrWhiteSpace(state!.LastModified))
                resumeLastModified = NormalizeHttpDate(state.LastModified);
            if (resumeETag is null && resumeLastModified is null)
                canResume = false;
        }

        var offset = canResume ? existing : 0;
        if (!canResume && File.Exists(destination)) File.Delete(destination);

        HttpResponseMessage response;
        var append = false;
        // At most two sends: the initial (possibly resumed) request, plus
        // one unconditional restart when a 206 response does not provably
        // start at the resumed offset.
        for (var attempt = 0; ; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            if (offset > 0)
            {
                request.Headers.Range = new RangeHeaderValue(offset, null);
                if (resumeETag is not null)
                    request.Headers.TryAddWithoutValidation("If-Range", resumeETag);
                else if (resumeLastModified is not null)
                    request.Headers.TryAddWithoutValidation("If-Range", resumeLastModified);
            }

            response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (response.RequestMessage?.RequestUri is { } finalUri &&
                !IsAllowedDownloadUri(finalUri.ToString(), out _))
            {
                response.Dispose();
                throw new HttpRequestException("The download redirected to an untrusted URL.");
            }
            if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable && offset > 0)
            {
                response.Dispose();
                File.Delete(destination);
                if (File.Exists(metadataPath)) File.Delete(metadataPath);
                throw new IOException("The server rejected the resume range. Retry the download.");
            }

            if (!response.IsSuccessStatusCode)
            {
                var status = response.StatusCode;
                var reason = response.ReasonPhrase;
                response.Dispose();
                throw new HttpRequestException($"The server returned {(int)status} {reason}.");
            }

            if (response.StatusCode == HttpStatusCode.PartialContent)
            {
                // SDR-09: only a 206 whose Content-Range starts exactly at
                // the resumed offset may be appended. A mismatched or
                // missing Content-Range means the body is not the suffix of
                // the file we already hold (appending it splices an old
                // prefix onto a new suffix), so discard this response,
                // truncate, and restart with a fresh unconditional request
                // whose body is the whole file.
                if (response.Content.Headers.ContentRange?.From == offset)
                {
                    append = offset > 0;
                    break;
                }

                response.Dispose();
                if (attempt > 0)
                    throw new IOException("The server sent a partial response that does not match the requested range. Retry the download.");
                if (File.Exists(destination)) File.Delete(destination);
                offset = 0;
                continue;
            }

            append = false;
            break;
        }

        if (!append)
        {
            offset = 0;
            if (File.Exists(destination)) File.Delete(destination);
        }

        try
        {
            long total;
            if (expectedSize > 0)
                total = expectedSize;
            else if (response.Content.Headers.ContentRange?.Length is { } rangeLength)
                total = rangeLength;
            else if (append && response.Content.Headers.ContentLength is { } suffixLength)
                total = offset + suffixLength;
            else
                total = response.Content.Headers.ContentLength ?? 0;

            // X-09: unknown-size downloads (expectedSize == 0) get a hard
            // cap (caller param or the 64 GiB default) so a server cannot
            // stream an unbounded body to disk; known-size downloads cap at
            // the expected size exactly as before.
            var effectiveCap = expectedSize > 0 ? expectedSize
                : maxBytes > 0 ? maxBytes : DefaultUnknownSizeMaxBytes;
            if (total > effectiveCap)
                throw new IOException($"The download exceeds the maximum allowed size ({effectiveCap:N0} bytes).");

            // SDR-09: persist LastModified as an RFC 1123 HTTP-date (not
            // ISO-8601) so a later If-Range date validator can match on
            // strict servers.
            var nextState = new ResumeState(url, total,
                response.Headers.ETag?.Tag,
                response.Content.Headers.LastModified?.ToUniversalTime().ToString("r", CultureInfo.InvariantCulture));
            await File.WriteAllTextAsync(metadataPath, JsonSerializer.Serialize(nextState), cancellationToken);

            await using var source = await response.Content.ReadAsStreamAsync(cancellationToken);
            await using var target = new FileStream(destination, append ? FileMode.Append : FileMode.Create,
                FileAccess.Write, FileShare.None, 128 * 1024, useAsync: true);
            var buffer = new byte[128 * 1024];
            var received = offset;
            var lastReport = 0L;
            using var readTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            while (true)
            {
                readTimeout.CancelAfter(TimeSpan.FromSeconds(60));
                var read = await source.ReadAsync(buffer, readTimeout.Token);
                if (read <= 0) break;
                if (total > 0 && received + read > total)
                    throw new IOException("The server sent more data than the expected file size.");
                if (received + read > effectiveCap)
                    throw new IOException($"The download exceeds the maximum allowed size ({effectiveCap:N0} bytes).");
                await target.WriteAsync(buffer.AsMemory(0, read), readTimeout.Token);
                received += read;
                if (Environment.TickCount64 - lastReport > 120)
                {
                    lastReport = Environment.TickCount64;
                    progress?.Invoke(received, total);
                }
            }

            progress?.Invoke(received, total);
            if (total > 0 && received != total)
                throw new IOException($"The download ended at {received:N0} of {total:N0} bytes.");

            if (File.Exists(metadataPath)) File.Delete(metadataPath);
        }
        finally
        {
            response.Dispose();
        }
    }

    private static string? NormalizeHttpDate(string value)
    {
        // Strict formats only: the RFC 1123 HTTP-date ("r") written by
        // current builds, or the round-trip ISO-8601 ("O") values written
        // by older builds (normalised to an HTTP-date for If-Range).
        // Anything else is not a validator.
        foreach (var format in new[] { "r", "O" })
        {
            if (DateTimeOffset.TryParseExact(value.Trim(), format, CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed))
            {
                return parsed.ToUniversalTime().ToString("r", CultureInfo.InvariantCulture);
            }
        }

        return null;
    }

    private static bool IsAllowedDownloadUri(string value, out Uri? uri)
    {
        uri = null;
        if (!Uri.TryCreate(value, UriKind.Absolute, out var parsed)) return false;
        uri = parsed;
        if (parsed.Scheme == Uri.UriSchemeHttps) return true;
        return parsed.Scheme == Uri.UriSchemeHttp && (parsed.IsLoopback || parsed.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase));
    }
}
