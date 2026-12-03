using Intellifer.Hub.Domain;

namespace Intellifer.Hub.Application;

public static class WhatsAppChat
{
    /// <summary>WhatsApp chat id for a phone number in any format: +91 98765 43210 -> 919876543210@c.us.</summary>
    public static string? FromPhone(ISenderNormalizer normalizer, string? phone)
    {
        if (string.IsNullOrWhiteSpace(phone))
            return null;
        var e164 = normalizer.Normalize(ChannelType.WhatsApp, phone);
        var digits = new string(e164.Where(char.IsDigit).ToArray());
        return e164.StartsWith('+') && digits.Length >= 8 ? digits + "@c.us" : null;
    }
}
