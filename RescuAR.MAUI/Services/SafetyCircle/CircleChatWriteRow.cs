using Supabase.Postgrest.Attributes;
using Supabase.Postgrest.Models;

namespace RescuAR.App.Services.SafetyCircle;

// Matches the live public.safety_circle_messages schema (id, circle_id, sender_id, sender_name, sender_avatar, message, created_at).
[Table("safety_circle_messages")]
public sealed class CircleChatWriteRow : BaseModel
{
    private const string MediaHeaderPrefix = "[RESCUAR_MEDIA:";

    [PrimaryKey("id", true)] public string Id { get; set; } = "";
    [Column("circle_id")] public string CircleId { get; set; } = "";
    [Column("sender_id")] public string UserId { get; set; } = "";
    [Column("sender_name")] public string SenderName { get; set; } = "";
    [Column("sender_avatar")] public string AvatarUrl { get; set; } = "";
    [Column("message")] public string Text { get; set; } = "";
    [Column("created_at")] public DateTime CreatedAt { get; set; }

    public static string EncodeMessagePayload(string text, string mediaUrl, string mediaType)
    {
        string cleanText = text ?? "";
        if (!string.IsNullOrWhiteSpace(mediaUrl) && mediaType is "Image" or "Video")
        {
            string header = $"{MediaHeaderPrefix}{mediaType}|{mediaUrl}]";
            return string.IsNullOrEmpty(cleanText) ? header : $"{header}\n{cleanText}";
        }
        return cleanText;
    }

    public static (string Text, string MediaUrl, string MediaType) DecodeMessagePayload(string? raw)
    {
        string value = raw ?? "";
        if (value.StartsWith(MediaHeaderPrefix, StringComparison.Ordinal))
        {
            int closeBracket = value.IndexOf(']');
            if (closeBracket > MediaHeaderPrefix.Length)
            {
                string meta = value.Substring(MediaHeaderPrefix.Length, closeBracket - MediaHeaderPrefix.Length);
                int sep = meta.IndexOf('|');
                if (sep > 0)
                {
                    string kind = meta.Substring(0, sep);
                    string url = meta.Substring(sep + 1);
                    if (kind is "Image" or "Video" && !string.IsNullOrWhiteSpace(url))
                    {
                        string remainder = closeBracket + 1 < value.Length ? value.Substring(closeBracket + 1) : "";
                        if (remainder.StartsWith("\r\n", StringComparison.Ordinal)) remainder = remainder.Substring(2);
                        else if (remainder.StartsWith("\n", StringComparison.Ordinal)) remainder = remainder.Substring(1);
                        return (remainder, url, kind);
                    }
                }
            }
        }
        return (value, "", "Text");
    }

    public static CircleChatWriteRow From(CircleChatMessage message) => new()
    {
        Id = message.Id,
        CircleId = message.CircleId,
        UserId = message.UserId,
        SenderName = message.SenderName,
        AvatarUrl = message.AvatarUrl,
        Text = EncodeMessagePayload(message.Text, message.MediaUrl, message.MediaType),
        CreatedAt = message.CreatedAt.UtcDateTime
    };
}
