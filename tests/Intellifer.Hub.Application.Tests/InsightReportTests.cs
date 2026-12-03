using System.Text;
using Intellifer.Hub.Application;
using Intellifer.Hub.Application.Options;
using Intellifer.Hub.Domain;
using Microsoft.Extensions.Logging.Abstractions;

namespace Intellifer.Hub.Application.Tests;

public sealed class InsightReportTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 2, 4, 0, 0, TimeSpan.Zero);
    private readonly FakeStore _store = new();
    private readonly FakeEmployees _employees = new();

    [Fact]
    public async Task Report_goes_out_by_email_and_whatsapp_to_the_recipient_only()
    {
        _employees.Found = [new TeamMember("Asha Rao", "Asha.Rao@example.com", "+91 98765 43210")];
        var job = Job();
        _store.Due.Add(job);

        Assert.Equal(2, await Forwarder().RunOnceAsync(CancellationToken.None));

        var (_, messages, note) = Assert.Single(_store.Completed);
        Assert.Null(note);
        Assert.Equal((ChannelType.Email, "asha.rao@example.com", ""), (messages[0].Channel, messages[0].Recipient, messages[0].ThreadKey));
        Assert.Equal("End of day · Asha Rao · Tue 1 Dec", messages[0].Subject);
        Assert.Contains("Completed: 10h", messages[0].Body);
        Assert.Equal((ChannelType.WhatsApp, "919876543210@c.us", job.Summary), (messages[1].Channel, messages[1].Recipient, messages[1].Body));
        Assert.All(messages, message => Assert.Equal(job.Id, message.InsightReportId));
    }

    [Theory]
    [InlineData("asha.rao@example.com", null)]
    [InlineData("ashaXrao@example.com", "9876543210")] // Odoo's search can return near matches.
    public async Task Without_a_number_for_exactly_this_email_only_the_email_is_sent(string email, string? phone)
    {
        _employees.Found = [new TeamMember("Someone", email, phone)];
        _store.Due.Add(Job());

        await Forwarder().RunOnceAsync(CancellationToken.None);

        var (_, messages, note) = Assert.Single(_store.Completed);
        Assert.Equal(ChannelType.Email, Assert.Single(messages).Channel);
        Assert.Contains("no work phone", note);
    }

    [Fact]
    public async Task Email_shared_by_employees_with_different_numbers_gets_no_whatsapp()
    {
        _employees.Found =
        [
            new TeamMember("Asha", "asha.rao@example.com", "9876543210"),
            new TeamMember("Ravi", "asha.rao@example.com", "9123456789")
        ];
        _store.Due.Add(Job());

        await Forwarder().RunOnceAsync(CancellationToken.None);

        Assert.Equal(ChannelType.Email, Assert.Single(Assert.Single(_store.Completed).Messages).Channel);
    }

    [Fact]
    public async Task Odoo_failure_is_retried_then_the_email_goes_out_anyway()
    {
        _employees.Failure = new InvalidOperationException("Odoo is down");
        _store.Due.Add(Job());
        await Forwarder().RunOnceAsync(CancellationToken.None);

        Assert.Empty(_store.Completed);
        Assert.Equal(Now.AddSeconds(30), Assert.Single(_store.Retried));

        _store.Due[0] = Job() with { Attempts = InsightReportForwarder.MaxLookups - 1 };
        await Forwarder().RunOnceAsync(CancellationToken.None);

        var (_, messages, note) = Assert.Single(_store.Completed);
        Assert.Equal(ChannelType.Email, Assert.Single(messages).Channel);
        Assert.Contains("Odoo is down", note);
    }

    [Fact]
    public async Task Only_listed_emails_get_reports_when_a_test_list_is_set()
    {
        _store.Due.Add(Job());
        _store.Due.Add(Job() with { RecipientEmail = "someone.else@example.com" });

        Assert.Equal(1, await Forwarder("me@example.com, Asha.Rao@example.com").RunOnceAsync(CancellationToken.None));

        Assert.Equal("asha.rao@example.com", Assert.Single(_store.Completed[0].Messages).Recipient);
        Assert.Empty(_store.Completed[1].Messages);
        Assert.Contains("INSIGHTS_ONLY_TO", _store.Completed[1].Note);
    }

    [Fact]
    public void Signature_must_match_the_body_the_secret_and_the_time()
    {
        // Computed independently: printf '1796184000.{"a":1}' | openssl dgst -sha256 -hmac secret
        const string Signature = "sha256=021c705e13dc019bd04047f08d20cc2059ff6529f7b1276bebd72625538ed12b";
        const string Timestamp = "1796184000";
        var body = Encoding.UTF8.GetBytes("{\"a\":1}");
        var sentAt = DateTimeOffset.FromUnixTimeSeconds(1796184000);

        Assert.True(InsightSignature.IsValid("secret", Timestamp, Signature, body, sentAt.AddMinutes(5)));
        Assert.False(InsightSignature.IsValid("secret", Timestamp, Signature, body, sentAt.AddSeconds(301)));
        Assert.False(InsightSignature.IsValid("secret", Timestamp, Signature, body, sentAt.AddSeconds(-301)));
        Assert.False(InsightSignature.IsValid("other", Timestamp, Signature, body, sentAt));
        Assert.False(InsightSignature.IsValid("secret", Timestamp, Signature, "{\"a\":2}"u8, sentAt));
        Assert.False(InsightSignature.IsValid("secret", Timestamp, "sha256=é", body, sentAt));
        Assert.False(InsightSignature.IsValid("secret", null, null, body, sentAt));
        Assert.False(InsightSignature.IsValid("", Timestamp, Signature, body, sentAt));
    }

    [Fact]
    public void Email_carries_the_pdf_and_a_safe_file_name()
    {
        var mime = EmailMime.Build(
            "asha@example.com",
            "Report",
            "Hello",
            attachment: new OutboundAttachment("End of day\r\nBcc: x@example.com.pdf", "application/pdf", "%PDF-1.4 test"u8.ToArray()));

        Assert.Contains("Content-Type: multipart/mixed; boundary=", mime);
        Assert.Contains(Convert.ToBase64String("%PDF-1.4 test"u8), mime);
        Assert.Contains("filename*=UTF-8''End%20of%20day%0D%0ABcc", mime);
        Assert.DoesNotContain("\nBcc:", mime);
    }

    private InsightReportForwarder Forwarder(string? onlyTo = null) => new(
        _store,
        _employees,
        new SenderNormalizer(Microsoft.Extensions.Options.Options.Create(new HubOptions())),
        Microsoft.Extensions.Options.Options.Create(new PlaneOptions()),
        Microsoft.Extensions.Options.Options.Create(new HubOptions { InsightsOnlyTo = onlyTo }),
        new FixedClock(),
        NullLogger<InsightReportForwarder>.Instance);

    private static InsightReportJob Job() => new(
        Guid.NewGuid(),
        "employee-day",
        "End of day report",
        "Asha Rao",
        "asha.rao@example.com",
        "End of day · Asha Rao · Tue 1 Dec\nCompleted: 10h (2 tasks)",
        0);

    private sealed class FixedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class FakeEmployees : IEmployeeDirectory
    {
        public IReadOnlyList<TeamMember> Found { get; set; } = [];
        public Exception? Failure { get; set; }
        public bool IsConfigured => true;

        public Task<IReadOnlyList<TeamMember>> FindEmployeesAsync(string workEmail, CancellationToken cancellationToken) =>
            Failure is null ? Task.FromResult(Found) : Task.FromException<IReadOnlyList<TeamMember>>(Failure);
    }

    private sealed class FakeStore : IInsightReportStore
    {
        public List<InsightReportJob> Due { get; } = [];
        public List<(Guid Id, IReadOnlyList<OutboundDraft> Messages, string? Note)> Completed { get; } = [];
        public List<DateTimeOffset> Retried { get; } = [];

        public Task<bool> AddAsync(InsightReportDraft report, DateTimeOffset now, CancellationToken cancellationToken) =>
            Task.FromResult(true);

        public Task<IReadOnlyList<InsightReportJob>> GetDueAsync(int take, DateTimeOffset now, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<InsightReportJob>>(Due.ToList());

        public Task CompleteAsync(Guid id, IReadOnlyList<OutboundDraft> messages, string? note, DateTimeOffset now, CancellationToken cancellationToken)
        {
            Completed.Add((id, messages, note));
            return Task.CompletedTask;
        }

        public Task RetryAsync(Guid id, string error, DateTimeOffset retryAt, CancellationToken cancellationToken)
        {
            Retried.Add(retryAt);
            return Task.CompletedTask;
        }

        public Task<int> ClearContentAsync(DateTimeOffset receivedBefore, CancellationToken cancellationToken) => Task.FromResult(0);
    }
}
