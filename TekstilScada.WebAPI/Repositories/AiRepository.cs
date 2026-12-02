using MySql.Data.MySqlClient;
using System.Text.Json;
using TekstilScada.Core.Models;

namespace TekstilScada.WebAPI.Repositories
{
    public class AiRepository
    {
        private readonly string _connectionString;
        private static bool _tablesEnsured = false;
        private static readonly object _tableLock = new();

        public AiRepository(IConfiguration configuration)
        {
            _connectionString = configuration.GetConnectionString("CentralConnection")
                ?? throw new InvalidOperationException("CentralConnection bulunamadı.");

            if (!_tablesEnsured)
            {
                lock (_tableLock)
                {
                    if (!_tablesEnsured)
                    {
                        EnsureTables();
                        _tablesEnsured = true;
                    }
                }
            }
        }

        private void EnsureTables()
        {
            const string sql = @"
        CREATE TABLE IF NOT EXISTS UserAiConversations (
            Id INT AUTO_INCREMENT PRIMARY KEY,
            UserId INT NOT NULL,
            CompanyId INT NOT NULL,
            FactoryId INT NOT NULL,
            Title VARCHAR(255) NOT NULL,
            ContextSummary TEXT NULL,
            CreatedAt DATETIME DEFAULT CURRENT_TIMESTAMP,
            UpdatedAt DATETIME DEFAULT CURRENT_TIMESTAMP ON UPDATE CURRENT_TIMESTAMP,
            INDEX idx_user_factory (UserId, FactoryId)
        ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;

        CREATE TABLE IF NOT EXISTS UserAiMessages (
            Id INT AUTO_INCREMENT PRIMARY KEY,
            ConversationId INT NOT NULL,
            Role VARCHAR(20) NOT NULL,
            Content LONGTEXT NOT NULL,
            WidgetSpecJson LONGTEXT NULL,
            CreatedAt DATETIME DEFAULT CURRENT_TIMESTAMP,
            INDEX idx_conv (ConversationId)
        ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;

        CREATE TABLE IF NOT EXISTS UserDashboardWidgets (
            Id INT AUTO_INCREMENT PRIMARY KEY,
            UserId INT NOT NULL,
            FactoryId INT NOT NULL,
            Title VARCHAR(255) NOT NULL,
            WidgetType VARCHAR(50) NOT NULL,
            PromptQuery TEXT NULL,
            WidgetSpecJson LONGTEXT NOT NULL,
            SortOrder INT DEFAULT 0,
            CreatedAt DATETIME DEFAULT CURRENT_TIMESTAMP,
            INDEX idx_widget_user_factory (UserId, FactoryId)
        ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;";

            using var conn = new MySqlConnection(_connectionString);
            conn.Open();
            using var cmd = new MySqlCommand(sql, conn);
            cmd.ExecuteNonQuery();
        }
        public async Task<int> CreateConversationAsync(int userId, int companyId, int factoryId, string firstMessage)
        {
            string title = firstMessage.Length > 60 ? firstMessage[..57] + "..." : firstMessage;
            const string sql = @"
                INSERT INTO UserAiConversations (UserId, CompanyId, FactoryId, Title)
                VALUES (@UserId, @CompanyId, @FactoryId, @Title);
                SELECT LAST_INSERT_ID();";

            await using var conn = new MySqlConnection(_connectionString);
            await conn.OpenAsync();
            await using var cmd = new MySqlCommand(sql, conn);
            cmd.Parameters.AddWithValue("@UserId", userId);
            cmd.Parameters.AddWithValue("@CompanyId", companyId);
            cmd.Parameters.AddWithValue("@FactoryId", factoryId);
            cmd.Parameters.AddWithValue("@Title", title);

            var result = await cmd.ExecuteScalarAsync();
            return Convert.ToInt32(result);
        }

        public async Task SaveMessageAsync(int conversationId, string role, string content, string? widgetSpecJson)
        {
            const string sql = @"
                INSERT INTO UserAiMessages (ConversationId, Role, Content, WidgetSpecJson)
                VALUES (@ConversationId, @Role, @Content, @WidgetSpecJson);
                UPDATE UserAiConversations SET UpdatedAt = CURRENT_TIMESTAMP WHERE Id = @ConversationId;";

            await using var conn = new MySqlConnection(_connectionString);
            await conn.OpenAsync();
            await using var cmd = new MySqlCommand(sql, conn);
            cmd.Parameters.AddWithValue("@ConversationId", conversationId);
            cmd.Parameters.AddWithValue("@Role", role);
            cmd.Parameters.AddWithValue("@Content", content);
            cmd.Parameters.AddWithValue("@WidgetSpecJson", (object?)widgetSpecJson ?? DBNull.Value);
            await cmd.ExecuteNonQueryAsync();
        }

        public async Task<List<AiMessageDto>> GetRecentMessagesAsync(int conversationId, int limit = 6)
        {
            const string sql = @"
                SELECT Id, Role, Content, WidgetSpecJson, CreatedAt
                FROM (
                    SELECT Id, Role, Content, WidgetSpecJson, CreatedAt
                    FROM UserAiMessages
                    WHERE ConversationId = @ConversationId
                    ORDER BY Id DESC
                    LIMIT @Limit
                ) sub
                ORDER BY Id ASC;";

            var list = new List<AiMessageDto>();
            await using var conn = new MySqlConnection(_connectionString);
            await conn.OpenAsync();
            await using var cmd = new MySqlCommand(sql, conn);
            cmd.Parameters.AddWithValue("@ConversationId", conversationId);
            cmd.Parameters.AddWithValue("@Limit", limit);

            await using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                string? widgetJson = reader.IsDBNull(3) ? null : reader.GetString(3);
                AiWidgetSpec? widget = null;
                if (!string.IsNullOrWhiteSpace(widgetJson))
                {
                    try { widget = JsonSerializer.Deserialize<AiWidgetSpec>(widgetJson); } catch { }
                }

                list.Add(new AiMessageDto
                {
                    Id = reader.GetInt32(0),
                    Role = reader.GetString(1),
                    Content = reader.GetString(2),
                    Widget = widget,
                    CreatedAt = reader.GetDateTime(4)
                });
            }
            return list;
        }

        public async Task<string?> GetConversationSummaryAsync(int conversationId)
        {
            const string sql = "SELECT ContextSummary FROM UserAiConversations WHERE Id = @Id LIMIT 1;";
            await using var conn = new MySqlConnection(_connectionString);
            await conn.OpenAsync();
            await using var cmd = new MySqlCommand(sql, conn);
            cmd.Parameters.AddWithValue("@Id", conversationId);
            var res = await cmd.ExecuteScalarAsync();
            return res == null || res == DBNull.Value ? null : res.ToString();
        }

        public async Task<List<AiConversationDto>> GetUserConversationsAsync(int userId, int factoryId)
        {
            const string sql = @"
                SELECT Id, Title, UpdatedAt
                FROM UserAiConversations
                WHERE UserId = @UserId AND FactoryId = @FactoryId
                ORDER BY UpdatedAt DESC
                LIMIT 30;";

            var list = new List<AiConversationDto>();
            await using var conn = new MySqlConnection(_connectionString);
            await conn.OpenAsync();
            await using var cmd = new MySqlCommand(sql, conn);
            cmd.Parameters.AddWithValue("@UserId", userId);
            cmd.Parameters.AddWithValue("@FactoryId", factoryId);

            await using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                list.Add(new AiConversationDto
                {
                    Id = reader.GetInt32(0),
                    Title = reader.GetString(1),
                    UpdatedAt = reader.GetDateTime(2)
                });
            }
            return list;
        }

        public async Task<bool> IsConversationOwnedByUserAsync(int conversationId, int userId)
        {
            const string sql = "SELECT COUNT(1) FROM UserAiConversations WHERE Id = @Id AND UserId = @UserId;";
            await using var conn = new MySqlConnection(_connectionString);
            await conn.OpenAsync();
            await using var cmd = new MySqlCommand(sql, conn);
            cmd.Parameters.AddWithValue("@Id", conversationId);
            cmd.Parameters.AddWithValue("@UserId", userId);
            return Convert.ToInt32(await cmd.ExecuteScalarAsync()) > 0;
        }

        public async Task<int> PinWidgetAsync(int userId, PinWidgetRequest req)
        {
            const string sql = @"
                INSERT INTO UserDashboardWidgets (UserId, FactoryId, Title, WidgetType, PromptQuery, WidgetSpecJson)
                VALUES (@UserId, @FactoryId, @Title, @WidgetType, @PromptQuery, @WidgetSpecJson);
                SELECT LAST_INSERT_ID();";

            await using var conn = new MySqlConnection(_connectionString);
            await conn.OpenAsync();
            await using var cmd = new MySqlCommand(sql, conn);
            cmd.Parameters.AddWithValue("@UserId", userId);
            cmd.Parameters.AddWithValue("@FactoryId", req.FactoryId);
            cmd.Parameters.AddWithValue("@Title", req.Spec.Title);
            cmd.Parameters.AddWithValue("@WidgetType", req.Spec.WidgetType);
            cmd.Parameters.AddWithValue("@PromptQuery", req.PromptQuery);
            cmd.Parameters.AddWithValue("@WidgetSpecJson", JsonSerializer.Serialize(req.Spec));

            return Convert.ToInt32(await cmd.ExecuteScalarAsync());
        }

        public async Task<List<UserDashboardWidgetDto>> GetUserWidgetsAsync(int userId, int factoryId)
        {
            const string sql = @"
                SELECT Id, FactoryId, Title, WidgetType, PromptQuery, WidgetSpecJson
                FROM UserDashboardWidgets
                WHERE UserId = @UserId AND FactoryId = @FactoryId
                ORDER BY SortOrder ASC, Id DESC;";

            var list = new List<UserDashboardWidgetDto>();
            await using var conn = new MySqlConnection(_connectionString);
            await conn.OpenAsync();
            await using var cmd = new MySqlCommand(sql, conn);
            cmd.Parameters.AddWithValue("@UserId", userId);
            cmd.Parameters.AddWithValue("@FactoryId", factoryId);

            await using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                AiWidgetSpec spec;
                try
                {
                    spec = JsonSerializer.Deserialize<AiWidgetSpec>(reader.GetString(5)) ?? new AiWidgetSpec();
                }
                catch
                {
                    spec = new AiWidgetSpec { Title = reader.GetString(2) };
                }

                list.Add(new UserDashboardWidgetDto
                {
                    Id = reader.GetInt32(0),
                    FactoryId = reader.GetInt32(1),
                    Title = reader.GetString(2),
                    WidgetType = reader.GetString(3),
                    PromptQuery = reader.GetString(4),
                    Spec = spec
                });
            }
            return list;
        }

        public async Task DeleteUserWidgetAsync(int widgetId, int userId)
        {
            const string sql = "DELETE FROM UserDashboardWidgets WHERE Id = @Id AND UserId = @UserId;";
            await using var conn = new MySqlConnection(_connectionString);
            await conn.OpenAsync();
            await using var cmd = new MySqlCommand(sql, conn);
            cmd.Parameters.AddWithValue("@Id", widgetId);
            cmd.Parameters.AddWithValue("@UserId", userId);
            await cmd.ExecuteNonQueryAsync();
        }

        public async Task<bool> UserCanAccessFactoryAsync(int userId, int companyId, int factoryId, bool isSuperAdmin)
        {
            if (isSuperAdmin) return true;
            const string sql = "SELECT COUNT(1) FROM Factories WHERE Id = @FactoryId AND CompanyId = @CompanyId;";
            await using var conn = new MySqlConnection(_connectionString);
            await conn.OpenAsync();
            await using var cmd = new MySqlCommand(sql, conn);
            cmd.Parameters.AddWithValue("@FactoryId", factoryId);
            cmd.Parameters.AddWithValue("@CompanyId", companyId);
            return Convert.ToInt32(await cmd.ExecuteScalarAsync()) > 0;
        }
    }
}