using System.Formats.Asn1;
using System.Security.Cryptography.Pkcs;
using System.Text;
using System.Text.RegularExpressions;
using Intellifer.Hub.Application;
using Intellifer.Hub.Application.Options;
using Intellifer.Hub.Domain;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MimeKit;
using MimeKit.Cryptography;

namespace Intellifer.Hub.Infrastructure.Gmail;

/// <summary>The readable content of an encrypted email.</summary>
public sealed record DecryptedMail(
    string? Subject,
    string? Plain,
    string? Html,
    IReadOnlyList<string> AttachmentNames,
    IReadOnlyList<GmailImagePart> Images,
    IReadOnlyList<MailFile> Files);

/// <summary>
/// Opens S/MIME encrypted email (smime.p7m) with the support mailbox's certificate and private key (SMIME_PFX_PATH).
/// Signed content inside is unwrapped; the signature itself is not checked.
/// </summary>
public sealed partial class SmimeReader(IOptions<GmailOptions> options, ILogger<SmimeReader> logger)
{
    private const int MaxLayers = 6;
    private readonly Lock _gate = new();
    private TemporarySecureMimeContext? _context;

    /// <summary>True for a Gmail content type that holds S/MIME data.</summary>
    public static bool IsSmime(string? mimeType, string? fileName) =>
        mimeType is not null
            && (mimeType.StartsWith("application/pkcs7-mime", StringComparison.OrdinalIgnoreCase)
                || mimeType.StartsWith("application/x-pkcs7-mime", StringComparison.OrdinalIgnoreCase))
        || (fileName?.EndsWith(".p7m", StringComparison.OrdinalIgnoreCase) ?? false);

    /// <summary>
    /// Decrypts a whole raw email: finds its smime.p7m (the whole body, or an attachment of any declared type), then
    /// removes every encryption, signature and compression layer. Throws with a readable reason when it cannot.
    /// </summary>
    public DecryptedMail Read(byte[] rawEmail, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            var context = Context();
            using var stream = new MemoryStream(rawEmail, writable: false);
            var message = MimeMessage.Load(stream, cancellationToken);
            var p7m = message.BodyParts.OfType<MimePart>().FirstOrDefault(IsSmimePart)
                ?? throw new InvalidOperationException("The email has no smime.p7m part.");

            var data = Der(Decode(p7m, cancellationToken));
            string? subject = null;
            MimeEntity? entity = null;
            for (var step = 0; step < MaxLayers * 2; step++)
            {
                if (CmsKind(data) is { } kind)
                {
                    data = Unwrap(context, kind, data, cancellationToken);
                    continue;
                }

                if (!LooksLikeMime(data))
                    break;

                // Decrypted MIME: an email or a single part. It can hold yet another S/MIME layer (signed after encrypted).
                var inner = MimeMessage.Load(new MemoryStream(data, writable: false), cancellationToken);
                if (!string.IsNullOrWhiteSpace(inner.Subject))
                    subject ??= inner.Subject;
                entity = inner.Body;
                while (entity is MultipartSigned { Count: > 0 } signedParts)
                    entity = signedParts[0];
                if (entity is MimePart nested && IsSmimePart(nested))
                {
                    data = Der(Decode(nested, cancellationToken));
                    entity = null;
                    continue;
                }

                break;
            }

            if (entity is null && CmsKind(data) is not null)
                throw new InvalidOperationException("The smime.p7m has more layers than the hub unwraps.");

            string? plain = null, html = null;
            var names = new List<string>();
            var images = new List<GmailImagePart>();
            var files = new List<MailFile>();
            if (entity is not null)
                Collect(entity, 0, ref plain, ref html, ref subject, names, images, files, cancellationToken);
            else
            {
                // Not MIME: an encrypted file. Text is shown as the message; a named file ("report.xml.p7m") is also kept.
                var innerName = p7m.FileName is { } outer && outer.EndsWith(".p7m", StringComparison.OrdinalIgnoreCase) && Path.HasExtension(outer[..^4])
                    ? outer[..^4]
                    : null;
                var text = AsText(data);
                plain = text;
                if (text is null || innerName is not null)
                {
                    var name = innerName ?? "decrypted.bin";
                    var type = innerName is null ? "application/octet-stream" : MimeTypes.GetMimeType(name);
                    files.Add(new MailFile(name, type, data));
                    names.Add(name);
                    if (InboundAttachment.IsImage(type))
                        images.Add(new GmailImagePart(name, type, data.LongLength, null, data, false));
                }
            }

            // Nothing readable inside: fall back to the text around the attachment, if any.
            if (plain is null && html is null && !string.IsNullOrWhiteSpace(message.TextBody))
                plain = message.TextBody;
            return new DecryptedMail(subject, plain, html, names, images, files);
        }
    }

    private enum Cms
    {
        Enveloped,
        AuthEnveloped,
        Signed,
        Compressed
    }

    private static bool IsSmimePart(MimePart part) =>
        part is ApplicationPkcs7Mime || IsSmime(part.ContentType.MimeType, part.FileName);

    private static byte[] Decode(MimePart part, CancellationToken cancellationToken)
    {
        using var data = new MemoryStream();
        part.Content?.DecodeTo(data, cancellationToken);
        return data.ToArray();
    }

    /// <summary>smime.p7m is binary (DER) as sent by mail clients; some systems attach it as base64 or PEM text.</summary>
    private static byte[] Der(byte[] data)
    {
        if (data.Length > 0 && data[0] == 0x30)
            return data;

        var text = Encoding.ASCII.GetString(data);
        var base64 = string.Concat(text.Split('\n')
            .Select(line => line.Trim())
            .Where(line => !line.StartsWith("-----", StringComparison.Ordinal)));
        try
        {
            var decoded = Convert.FromBase64String(base64);
            if (decoded.Length > 0 && decoded[0] == 0x30)
                return decoded;
        }
        catch (FormatException)
        {
        }

        throw new InvalidOperationException("The smime.p7m attachment is not S/MIME data (neither binary nor base64).");
    }

    /// <summary>Which CMS structure the data is, read from its first object identifier; null when it is not CMS.</summary>
    private static Cms? CmsKind(byte[] data)
    {
        // SEQUENCE, its length (short, long or indefinite form), then the content type OID. Read by hand so a
        // truncated or streamed (indefinite-length) structure is still recognised.
        if (data.Length < 4 || data[0] != 0x30)
            return null;
        var offset = 1;
        offset += data[offset] < 0x80 || data[offset] == 0x80 ? 1 : 1 + (data[offset] & 0x7F);
        if (offset >= data.Length || data[offset] != 0x06)
            return null;
        try
        {
            var oid = AsnDecoder.ReadObjectIdentifier(data.AsSpan(offset), AsnEncodingRules.BER, out _);
            return oid switch
            {
                "1.2.840.113549.1.7.3" => Cms.Enveloped,
                "1.2.840.113549.1.9.16.1.23" => Cms.AuthEnveloped,
                "1.2.840.113549.1.7.2" => Cms.Signed,
                "1.2.840.113549.1.9.16.1.9" => Cms.Compressed,
                _ => null
            };
        }
        catch (AsnContentException)
        {
            return null;
        }
    }

    private static byte[] Unwrap(TemporarySecureMimeContext context, Cms kind, byte[] data, CancellationToken cancellationToken)
    {
        if (kind == Cms.AuthEnveloped)
            // Neither MimeKit nor BouncyCastle decrypts this yet.
            throw new InvalidOperationException(
                "The email is encrypted with AES-GCM (authEnveloped-data), which the hub cannot decrypt. The sender can use AES-CBC (e.g. AES-256-CBC) instead.");

        if (kind == Cms.Signed)
        {
            // The signed content only; the signature is not checked.
            var signed = new SignedCms();
            signed.Decode(data);
            return signed.ContentInfo.Content;
        }

        using var input = new MemoryStream(data, writable: false);
        using var output = new MemoryStream();
        if (kind == Cms.Enveloped)
            context.DecryptTo(input, output, cancellationToken);
        else
            context.DecompressTo(input, output, cancellationToken);
        return output.ToArray();
    }

    /// <summary>True when the data starts with mail headers such as Content-Type or Subject.</summary>
    private static bool LooksLikeMime(byte[] data)
    {
        var head = Encoding.Latin1.GetString(data, 0, Math.Min(data.Length, 8_192)).Replace("\r\n", "\n");
        var block = head.Split("\n\n", 2)[0].Split('\n');
        return block.Length > 0
            && HeaderLine().IsMatch(block[0])
            && block.Any(line => KnownHeader().IsMatch(line));
    }

    /// <summary>The data as text when it is UTF-8 without control bytes; otherwise null.</summary>
    private static string? AsText(byte[] data)
    {
        if (data.AsSpan(0, Math.Min(data.Length, 8_192)).IndexOf((byte)0) >= 0)
            return null;
        try
        {
            var text = new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(data).TrimStart('﻿');
            return string.IsNullOrWhiteSpace(text) ? null : text;
        }
        catch (DecoderFallbackException)
        {
            return null;
        }
    }

    [GeneratedRegex(@"^[!-9;-~]+:")]
    private static partial Regex HeaderLine();

    [GeneratedRegex(@"^(content-type|mime-version|subject|from|to|date):", RegexOptions.IgnoreCase)]
    private static partial Regex KnownHeader();

    private TemporarySecureMimeContext Context()
    {
        if (_context is not null)
            return _context;

        var settings = options.Value;
        if (string.IsNullOrWhiteSpace(settings.SmimePfxPath))
            throw new InvalidOperationException("Encrypted email needs SMIME_PFX_PATH (the support mailbox's .pfx) in .env.");
        if (!File.Exists(settings.SmimePfxPath))
            throw new InvalidOperationException($"The certificate file {settings.SmimePfxPath} was not found (see SMIME_PFX_PATH).");

        var context = new TemporarySecureMimeContext();
        try
        {
            var password = settings.SmimePfxPassword ?? "";
            try
            {
                using var pfx = File.OpenRead(settings.SmimePfxPath);
                context.Import(pfx, password);
            }
            catch (Exception first) when (password.Length == 0)
            {
                // A .pfx with no protection at all must be opened with no password rather than an empty one, which
                // MimeKit cannot do; .NET's loader can, and hands the key over. Otherwise report the first problem.
                try
                {
                    var certificate = System.Security.Cryptography.X509Certificates.X509CertificateLoader.LoadPkcs12FromFile(
                        settings.SmimePfxPath,
                        null,
                        System.Security.Cryptography.X509Certificates.X509KeyStorageFlags.Exportable
                        | System.Security.Cryptography.X509Certificates.X509KeyStorageFlags.EphemeralKeySet);
                    if (!certificate.HasPrivateKey)
                        throw new InvalidOperationException("no private key");
                    context.Import(certificate);
                }
                catch (Exception)
                {
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(first);
                }
            }
        }
        catch (Exception exception) when (exception is not InvalidOperationException)
        {
            context.Dispose();
            throw new InvalidOperationException($"Could not open {settings.SmimePfxPath}: wrong SMIME_PFX_PASSWORD or not a .pfx file ({exception.Message}).", exception);
        }

        logger.LogInformation("Loaded the S/MIME certificate {Path} for encrypted email", settings.SmimePfxPath);
        return _context = context;
    }

    private static void Collect(
        MimeEntity entity,
        int depth,
        ref string? plain,
        ref string? html,
        ref string? subject,
        List<string> names,
        List<GmailImagePart> images,
        List<MailFile> files,
        CancellationToken cancellationToken)
    {
        if (depth > 20)
            return;

        switch (entity)
        {
            case Multipart multipart:
                foreach (var child in multipart)
                    Collect(child, depth + 1, ref plain, ref html, ref subject, names, images, files, cancellationToken);
                return;
            // A whole email inside (S/MIME 4 protected headers, or a forwarded mail): its subject and its parts count.
            case MessagePart { Message: { } inner }:
                subject ??= inner.Subject;
                if (inner.Body is not null)
                    Collect(inner.Body, depth + 1, ref plain, ref html, ref subject, names, images, files, cancellationToken);
                return;
            case MimePart part:
                var type = part.ContentType.MimeType;
                var isText = part is TextPart { IsPlain: true } or TextPart { IsHtml: true } && !part.IsAttachment;
                if (!isText)
                {
                    // Every file, for the API; images also go to the Plane ticket.
                    using var data = new MemoryStream();
                    part.Content?.DecodeTo(data, cancellationToken);
                    var bytes = data.ToArray();
                    var name = part.FileName ?? $"file-{files.Count + 1}.{part.ContentType.MediaSubtype}";
                    files.Add(new MailFile(name, type, bytes));
                    if (InboundAttachment.IsImage(type))
                        images.Add(new GmailImagePart(name, type, bytes.LongLength, null, bytes, !part.IsAttachment));
                }
                else if (part is TextPart text && !part.IsAttachment && text.IsPlain)
                    plain ??= text.Text;
                else if (part is TextPart htmlText && !part.IsAttachment && htmlText.IsHtml)
                    html ??= htmlText.Text;

                if (!string.IsNullOrWhiteSpace(part.FileName))
                    names.Add(part.FileName);
                return;
        }
    }
}
