namespace Intellifer.Hub.Domain.Entities;

public enum EncryptedMailFileState
{
    Pending = 1,
    Sent = 2,

    /// <summary>Refused by the API, or gave up after the maximum number of attempts.</summary>
    Failed = 3
}

/// <summary>A file from a decrypted email, uploaded to the API set in ENCRYPTED_MAIL_API_URL, with the API's answer.</summary>
public sealed class EncryptedMailFile
{
    public Guid Id { get; set; }

    /// <summary>The email it came from (messages.external_message_id).</summary>
    public string GmailMessageId { get; set; } = "";

    /// <summary>Its position among the email's files; with <see cref="GmailMessageId"/> it is unique.</summary>
    public int FileIndex { get; set; }

    public string FileName { get; set; } = "";

    public string ContentType { get; set; } = "";

    /// <summary>The file. Removed once the API has accepted it.</summary>
    public byte[]? Content { get; set; }

    public long Size { get; set; }

    public EncryptedMailFileState State { get; set; } = EncryptedMailFileState.Pending;

    public int Attempts { get; set; }

    public DateTimeOffset? NextAttemptAt { get; set; }

    public string? Error { get; set; }

    /// <summary>The API's HTTP status and response body.</summary>
    public int? ResponseStatus { get; set; }

    public string? Response { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset? SentAt { get; set; }
}
