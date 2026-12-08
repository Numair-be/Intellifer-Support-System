using Intellifer.Hub.Application;
using Intellifer.Hub.Domain;
using Intellifer.Hub.Infrastructure.Gmail;

namespace Intellifer.Hub.Infrastructure.Replies;

/// <summary>Replies by email, in the customer's original Gmail thread.</summary>
public sealed class GmailReplySender(GmailMailboxClient gmail) : IReplySender
{
    public ChannelType Channel => ChannelType.Email;

    public bool IsConfigured => gmail.IsConfigured;

    public Task<string?> SendAsync(OutboundJob reply, CancellationToken cancellationToken) =>
        gmail.SendReplyAsync(GmailThread(reply.ThreadKey), reply.Recipient, reply.Subject ?? "Update on your request", reply.Body, reply.Attachment, cancellationToken);

    /// <summary>An encrypted email's conversation key is "thread#message"; Gmail only knows the thread.</summary>
    public static string GmailThread(string threadKey) => threadKey.Split('#')[0];
}
