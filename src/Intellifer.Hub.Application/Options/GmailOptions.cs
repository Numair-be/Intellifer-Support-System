namespace Intellifer.Hub.Application.Options;

public sealed class GmailOptions
{
    public const string Section = "Gmail";

    public string? ClientId { get; set; }

    public string? ClientSecret { get; set; }

    public string? RefreshToken { get; set; }

    public string Mailbox { get; set; } = "me";

    /// <summary>0: never read the mailbox, only send.</summary>
    public int PollIntervalSeconds { get; set; } = 45;

    public int BootstrapDays { get; set; } = 7;

    public int BootstrapMaxMessages { get; set; } = 50;

    /// <summary>The support mailbox's certificate with its private key (.pfx), to read S/MIME encrypted email.</summary>
    public string? SmimePfxPath { get; set; }

    public string? SmimePfxPassword { get; set; }

    public string ProcessedLabel { get; set; } = "Support";

    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(ClientId)
        && !string.IsNullOrWhiteSpace(ClientSecret)
        && !string.IsNullOrWhiteSpace(RefreshToken);
}
