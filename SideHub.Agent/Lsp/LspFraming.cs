using System.Text;

namespace SideHub.Agent.Lsp;

/// <summary>
/// The base protocol of a language server on its standard streams: each message is a <c>Content-Length</c> header, an
/// empty line, then that many bytes of UTF-8 JSON.
/// </summary>
public sealed class LspFraming
{
    /// <summary>Largest message read from a server: a <c>workspace/symbol</c> of a large solution stays well below.</summary>
    public const int MaxMessageBytes = 32 * 1024 * 1024;

    private const int MaxHeaderBytes = 8 * 1024;

    private readonly Stream _input;

    public LspFraming(Stream input)
    {
        _input = new BufferedStream(input);
    }

    /// <summary>The next message, or null once the server closed its output. Throws <see cref="InvalidDataException"/>
    /// on a header it cannot read or a message past <see cref="MaxMessageBytes"/>.</summary>
    public async Task<string?> ReadAsync(CancellationToken ct)
    {
        var length = -1;
        var header = new StringBuilder();
        var read = 0;
        var one = new byte[1];
        while (true)
        {
            if (await _input.ReadAsync(one, ct) == 0)
                return header.Length == 0 && length < 0 ? null : throw new InvalidDataException("The server's output ended inside a header.");
            if (++read > MaxHeaderBytes)
                throw new InvalidDataException("A header of the server is too long.");
            var c = (char)one[0];
            if (c == '\r')
                continue;
            if (c != '\n')
            {
                header.Append(c);
                continue;
            }
            // An empty line ends the headers
            if (header.Length == 0)
                break;
            var line = header.ToString();
            header.Clear();
            var colon = line.IndexOf(':');
            if (colon > 0 && line[..colon].Trim().Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
            {
                if (!int.TryParse(line[(colon + 1)..].Trim(), out length) || length < 0)
                    throw new InvalidDataException("The server sent a Content-Length that is not a number.");
            }
        }
        if (length < 0)
            throw new InvalidDataException("The server sent a message without a Content-Length.");
        if (length > MaxMessageBytes)
            throw new InvalidDataException($"The server sent a message of {length} bytes, past the limit.");
        var body = new byte[length];
        await _input.ReadExactlyAsync(body, ct);
        return Encoding.UTF8.GetString(body);
    }

    /// <summary>The bytes to write for <paramref name="json"/>.</summary>
    public static byte[] Frame(string json)
    {
        var body = Encoding.UTF8.GetBytes(json);
        var header = Encoding.ASCII.GetBytes($"Content-Length: {body.Length}\r\n\r\n");
        var frame = new byte[header.Length + body.Length];
        header.CopyTo(frame, 0);
        body.CopyTo(frame, header.Length);
        return frame;
    }
}
