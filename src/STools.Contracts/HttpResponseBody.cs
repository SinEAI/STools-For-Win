using System.Buffers;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Text;

namespace STools.Contracts;

public static class HttpResponseBody
{
    public static async Task<string> ReadTextAsync(HttpContent content, int maxBytes, CancellationToken token)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxBytes);
        if (content.Headers.ContentLength > maxBytes) throw TooLarge();
        using var input = await content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var bytes = new MemoryStream();
        byte[] buffer = new byte[8192];
        int count;
        while ((count = await input.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, maxBytes - bytes.Length + 1)), token).ConfigureAwait(false)) != 0)
        {
            if (bytes.Length + count > maxBytes) throw TooLarge();
            bytes.Write(buffer, 0, count);
        }
        bytes.Position = 0;
        string? charset = content.Headers.ContentType?.CharSet?.Trim('"');
        using var reader = new StreamReader(bytes, string.IsNullOrEmpty(charset) ? Encoding.UTF8 : Encoding.GetEncoding(charset), true);
        return reader.ReadToEnd();
    }

    // SSE is UTF-8. Bound the incoming bytes before materializing either a string or a frame.
    public static async IAsyncEnumerable<string> ReadEventLinesAsync(Stream input, int maxBytes, int maxLineBytes,
        [EnumeratorCancellation] CancellationToken token)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxBytes);
        ArgumentOutOfRangeException.ThrowIfNegative(maxLineBytes);
        byte[] buffer = new byte[8192];
        var line = new ArrayBufferWriter<byte>();
        int total = 0;
        bool afterCr = false, first = true;
        string Decode()
        {
            var value = Encoding.UTF8.GetString(line.WrittenSpan);
            line.Clear();
            if (first && value.StartsWith('\uFEFF')) value = value[1..];
            first = false;
            return value;
        }

        while (true)
        {
            int count = await input.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, (long)maxBytes - total + 1)), token).ConfigureAwait(false);
            if (count == 0) break;
            if (count > maxBytes - total) throw TooLarge();
            total += count;
            int start = 0;
            while (start < count)
            {
                if (afterCr)
                {
                    afterCr = false;
                    if (buffer[start] == '\n' && ++start == count) break;
                }
                int end = buffer.AsSpan(start, count - start).IndexOfAny((byte)'\r', (byte)'\n');
                int length = end < 0 ? count - start : end;
                if (length > maxLineBytes - line.WrittenCount) throw TooLarge();
                line.Write(buffer.AsSpan(start, length));
                start += length;
                if (end < 0) break;
                afterCr = buffer[start++] == '\r';
                yield return Decode();
            }
        }
        if (line.WrittenCount != 0) yield return Decode();
    }

    private static InvalidDataException TooLarge() => new("服务响应超过大小限制。");
}
