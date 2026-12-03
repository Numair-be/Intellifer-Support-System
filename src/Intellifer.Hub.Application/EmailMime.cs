using System.Text;

namespace Intellifer.Hub.Application;

/// <summary>Builds the raw text of an outgoing email, with one attachment at most.</summary>
public static class EmailMime
{
    private const string Crlf = "\r\n";

    public static string Build(
        string to,
        string subject,
        string body,
        string? inReplyTo = null,
        string? references = null,
        OutboundAttachment? attachment = null)
    {
        var mime = new StringBuilder();
        mime.Append("To: ").Append(SingleLine(to)).Append(Crlf);
        mime.Append("Subject: =?UTF-8?B?").Append(Convert.ToBase64String(Encoding.UTF8.GetBytes(SingleLine(subject)))).Append("?=").Append(Crlf);
        if (!string.IsNullOrWhiteSpace(inReplyTo))
        {
            mime.Append("In-Reply-To: ").Append(SingleLine(inReplyTo)).Append(Crlf);
            mime.Append("References: ").Append(SingleLine(references ?? inReplyTo)).Append(Crlf);
        }

        mime.Append("MIME-Version: 1.0").Append(Crlf);
        if (attachment is null)
        {
            AppendText(mime, body);
            return mime.ToString();
        }

        var boundary = "hub-" + Guid.NewGuid().ToString("n");
        mime.Append("Content-Type: multipart/mixed; boundary=\"").Append(boundary).Append('"').Append(Crlf).Append(Crlf);
        mime.Append("--").Append(boundary).Append(Crlf);
        AppendText(mime, body);
        mime.Append(Crlf).Append("--").Append(boundary).Append(Crlf);
        mime.Append("Content-Type: ").Append(SingleLine(attachment.ContentType)).Append(Crlf);
        // RFC 2231 form: names outside ASCII survive, and no character can end the header early.
        mime.Append("Content-Disposition: attachment; filename*=UTF-8''").Append(Uri.EscapeDataString(attachment.FileName)).Append(Crlf);
        mime.Append("Content-Transfer-Encoding: base64").Append(Crlf).Append(Crlf);
        mime.Append(Convert.ToBase64String(attachment.Content ?? [], Base64FormattingOptions.InsertLineBreaks));
        mime.Append(Crlf).Append("--").Append(boundary).Append("--").Append(Crlf);
        return mime.ToString();
    }

    private static void AppendText(StringBuilder mime, string body)
    {
        mime.Append("Content-Type: text/plain; charset=UTF-8").Append(Crlf);
        mime.Append("Content-Transfer-Encoding: base64").Append(Crlf).Append(Crlf);
        var normalized = body.Replace(Crlf, "\n").Replace("\n", Crlf);
        mime.Append(Convert.ToBase64String(Encoding.UTF8.GetBytes(normalized), Base64FormattingOptions.InsertLineBreaks));
    }

    // Header values must not contain line breaks (header injection).
    private static string SingleLine(string value) => value.Replace("\r", " ").Replace("\n", " ").Trim();
}
