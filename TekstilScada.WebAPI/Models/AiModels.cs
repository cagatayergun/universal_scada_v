namespace TekstilScada.Core.Models
{
    public class AiChatRequest
    {
        public int? ConversationId { get; set; }
        public int FactoryId { get; set; }
        public string Message { get; set; } = string.Empty;
        public string UserLocale { get; set; } = "tr-TR";
    }

    public class AiChatResponse
    {
        public int ConversationId { get; set; }
        public string ReplyText { get; set; } = string.Empty;
        public AiWidgetSpec? Widget { get; set; }
    }

    public class AiConversationDto
    {
        public int Id { get; set; }
        public string Title { get; set; } = string.Empty;
        public DateTime UpdatedAt { get; set; }
    }

    public class AiMessageDto
    {
        public int Id { get; set; }
        public string Role { get; set; } = "user";
        public string Content { get; set; } = string.Empty;
        public AiWidgetSpec? Widget { get; set; }
        public DateTime CreatedAt { get; set; }
    }

    public class AiWidgetSpec
    {
        public string Title { get; set; } = string.Empty;
        public string WidgetType { get; set; } = "table"; // bar, line, pie, table
        public string XAxisLabel { get; set; } = string.Empty;
        public string YAxisLabel { get; set; } = string.Empty;
        public List<AiSeriesItem> Series { get; set; } = new();
        public List<Dictionary<string, object>> TableRows { get; set; } = new();
    }

    public class AiSeriesItem
    {
        public string Name { get; set; } = string.Empty;
        public List<string> Categories { get; set; } = new();
        public List<double> Values { get; set; } = new();
    }

    public class PinWidgetRequest
    {
        public int FactoryId { get; set; }
        public string PromptQuery { get; set; } = string.Empty;
        public AiWidgetSpec Spec { get; set; } = new();
    }

    public class UserDashboardWidgetDto
    {
        public int Id { get; set; }
        public int FactoryId { get; set; }
        public string Title { get; set; } = string.Empty;
        public string WidgetType { get; set; } = "table";
        public string PromptQuery { get; set; } = string.Empty;
        public AiWidgetSpec Spec { get; set; } = new();
    }
}