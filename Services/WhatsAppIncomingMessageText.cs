using Firebase.Models.WhatsApp;

namespace Firebase.Services;

internal static class WhatsAppIncomingMessageText
{
    internal static string? Extract(WhatsAppIncomingMessage message)
    {
        if (message.Type == "text" && message.Text != null)
            return message.Text.Body;
        if (message.Type == "interactive" && message.Interactive != null)
        {
            if (message.Interactive.Type == "button_reply" && message.Interactive.ButtonReply != null)
                return message.Interactive.ButtonReply.Id;
            if (message.Interactive.Type == "list_reply" && message.Interactive.ListReply != null)
                return message.Interactive.ListReply.Id;
        }
        else if (message.Type == "button" && message.Button != null)
            return message.Button.Payload ?? message.Button.Text;
        return null;
    }
}
