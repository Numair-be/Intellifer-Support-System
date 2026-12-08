using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Intellifer.Hub.Application.Options;
using Intellifer.Hub.Infrastructure.Gmail;
using Microsoft.Extensions.Logging.Abstractions;
using MimeKit;
using MimeKit.Cryptography;

namespace Intellifer.Hub.Application.Tests;

public sealed class SmimeReaderTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("smime-test").FullName;
    private readonly X509Certificate2 _support = Certificate("support@example.com");

    [Fact]
    public void Encrypted_email_is_decrypted_with_text_and_images()
    {
        var body = new Multipart("mixed")
        {
            new TextPart("plain") { Text = "Exception in ExtractTables: Object reference not set." },
            new MimePart("image", "png") { Content = new MimeContent(new MemoryStream([1, 2, 3])), FileName = "screen.png" },
            new MimePart("text", "plain") { Content = new MimeContent(new MemoryStream("log"u8.ToArray())), FileName = "app.log", IsAttachment = true }
        };

        var mail = Reader().Read(Encrypt(body, _support));

        Assert.Equal("Exception in ExtractTables: Object reference not set.", mail.Plain);
        var image = Assert.Single(mail.Images);
        Assert.Equal(("screen.png", "image/png"), (image.FileName, image.MimeType));
        Assert.Equal([1, 2, 3], image.InlineData!);
        Assert.Equal(["screen.png", "app.log"], mail.AttachmentNames);
        Assert.Equal(["screen.png", "app.log"], mail.Files.Select(file => file.FileName));
        Assert.Equal("log"u8.ToArray(), mail.Files[1].Data);
    }

    [Fact]
    public void Smime_p7m_attached_to_an_ordinary_email_is_decrypted()
    {
        // As some systems send it: a normal email with smime.p7m attached as a generic binary file.
        var inner = "Content-Type: text/plain\r\n\r\nERROR in Billing: invoice 4411 failed\r\n"u8.ToArray();
        var cms = new System.Security.Cryptography.Pkcs.EnvelopedCms(new System.Security.Cryptography.Pkcs.ContentInfo(inner));
        cms.Encrypt(new System.Security.Cryptography.Pkcs.CmsRecipient(_support));
        var message = new MimeMessage
        {
            Subject = "Encrypted alert",
            Body = new Multipart("mixed")
            {
                new TextPart("plain") { Text = "Please see the attached file." },
                new MimePart("application", "octet-stream")
                {
                    Content = new MimeContent(new MemoryStream(cms.Encode())),
                    FileName = "smime.p7m",
                    ContentTransferEncoding = ContentEncoding.Base64
                }
            }
        };
        using var raw = new MemoryStream();
        message.WriteTo(raw);

        Assert.Equal("ERROR in Billing: invoice 4411 failed", Reader().Read(raw.ToArray()).Plain?.Trim());
    }

    [Fact]
    public void Signed_then_encrypted_email_is_unwrapped()
    {
        var sender = Certificate("alerts@client.example");
        using var context = new TemporarySecureMimeContext();
        var signed = ApplicationPkcs7Mime.Sign(context, new CmsSigner(sender), new TextPart("plain") { Text = "Service failed: timeout" });

        Assert.Equal("Service failed: timeout", Reader().Read(Encrypt(signed, _support)).Plain);
    }

    [Fact]
    public void Email_for_another_certificate_gives_a_reason()
    {
        var raw = Encrypt(new TextPart("plain") { Text = "secret" }, Certificate("someone@else.example"));

        var error = Assert.ThrowsAny<Exception>(() => Reader().Read(raw));
        Assert.False(string.IsNullOrWhiteSpace(error.Message));
    }

    [Fact]
    public void Wrong_password_or_missing_file_says_so()
    {
        var raw = Encrypt(new TextPart("plain") { Text = "x" }, _support);

        Assert.Contains("SMIME_PFX_PASSWORD", Assert.Throws<InvalidOperationException>(() => Reader(password: "wrong").Read(raw)).Message);
        Assert.Contains("not found", Assert.Throws<InvalidOperationException>(() => Reader(path: Path.Combine(_folder, "none.pfx")).Read(raw)).Message);
        Assert.Contains("SMIME_PFX_PATH", Assert.Throws<InvalidOperationException>(() => Reader(path: "").Read(raw)).Message);
    }

    [Fact]
    public void Aes_gcm_email_says_why_it_cannot_be_read()
    {
        // The start of what "openssl cms -encrypt -aes-256-gcm" makes; MimeKit cannot create these.
        var raw = "Subject: x\r\nMIME-Version: 1.0\r\nContent-Type: application/pkcs7-mime; smime-type=authEnveloped-data; name=smime.p7m\r\n"u8.ToArray()
            .Concat("Content-Transfer-Encoding: base64\r\n\r\nMIAGCyqGSIb3DQEJEAEXoIAwgAIBADGB\r\n"u8.ToArray())
            .ToArray();

        Assert.Contains("AES-GCM", Assert.Throws<InvalidOperationException>(() => Reader().Read(raw)).Message);
    }

    [Theory]
    [InlineData("application/pkcs7-mime", null, true)]
    [InlineData("application/x-pkcs7-mime", null, true)]
    [InlineData("application/octet-stream", "smime.p7m", true)]
    [InlineData("application/pkcs7-signature", "smime.p7s", false)]
    [InlineData("text/plain", null, false)]
    public void Recognises_encrypted_parts(string type, string? name, bool expected) =>
        Assert.Equal(expected, SmimeReader.IsSmime(type, name));

    private SmimeReader Reader(string? path = null, string password = "pfx-pass")
    {
        if (path is null)
        {
            path = Path.Combine(_folder, "support.pfx");
            File.WriteAllBytes(path, _support.Export(X509ContentType.Pkcs12, "pfx-pass"));
        }

        return new SmimeReader(
            Microsoft.Extensions.Options.Options.Create(new GmailOptions { SmimePfxPath = path, SmimePfxPassword = password }),
            NullLogger<SmimeReader>.Instance);
    }

    /// <summary>A whole email whose body is encrypted to <paramref name="recipient"/>, as a mail server would deliver it.</summary>
    private static byte[] Encrypt(MimeEntity body, X509Certificate2 recipient)
    {
        using var context = new TemporarySecureMimeContext();
        var message = new MimeMessage
        {
            Subject = "Error report",
            Body = ApplicationPkcs7Mime.Encrypt(context, [new CmsRecipient(recipient)], body)
        };
        message.From.Add(MailboxAddress.Parse("alerts@client.example"));
        message.To.Add(MailboxAddress.Parse("support@example.com"));
        using var stream = new MemoryStream();
        message.WriteTo(stream);
        return stream.ToArray();
    }

    private static X509Certificate2 Certificate(string email)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest($"CN={email}, E={email}", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddEmailAddress(email);
        request.CertificateExtensions.Add(names.Build());
        request.CertificateExtensions.Add(new X509KeyUsageExtension(System.Security.Cryptography.X509Certificates.X509KeyUsageFlags.KeyEncipherment | System.Security.Cryptography.X509Certificates.X509KeyUsageFlags.DigitalSignature, false));
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));
        return X509CertificateLoader.LoadPkcs12(certificate.Export(X509ContentType.Pkcs12, ""), "", X509KeyStorageFlags.Exportable);
    }

    public void Dispose() => Directory.Delete(_folder, recursive: true);
}
