using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using System.Security.Claims;
using TekstilScada.Core.Models;
using TekstilScada.WebAPI.Repositories;
using TekstilScada.WebAPI.Services;

namespace TekstilScada.WebAPI.Controllers
{
    [Authorize]
    [ApiController]
    [Route("api/[controller]")]
    public class AiAssistantController : ControllerBase
    {
        private readonly VertexScadaOrchestrator _orchestrator;
        private readonly AiRepository _aiRepo;

        public AiAssistantController(
            VertexScadaOrchestrator orchestrator,
            AiRepository aiRepo)
        {
            _orchestrator = orchestrator;
            _aiRepo = aiRepo;
        }

        private (int UserId, int CompanyId, bool IsSuperAdmin) GetUserClaims()
        {
            int userId = int.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "0");
            int companyId = int.Parse(User.FindFirstValue("CompanyId") ?? "0");
            bool isSuperAdmin = User.IsInRole("SystemAdmin") || User.IsInRole("SuperAdmin");
            return (userId, companyId, isSuperAdmin);
        }

        [HttpPost("ask")]
        public async Task<ActionResult<AiChatResponse>> Ask([FromBody] AiChatRequest request)
        {
            if (string.IsNullOrWhiteSpace(request.Message))
                return BadRequest("Mesaj boş olamaz.");

            if (request.FactoryId <= 0)
                return BadRequest("Lütfen önce bir fabrika seçiniz.");

            var (userId, companyId, isSuperAdmin) = GetUserClaims();
            if (userId <= 0)
                return Unauthorized("Oturum bilgisi eksik. Lütfen çıkış yapıp tekrar giriş yapın.");

            if (!await _aiRepo.UserCanAccessFactoryAsync(userId, companyId, request.FactoryId, isSuperAdmin))
                return Forbid();

            if (request.ConversationId.HasValue &&
                !await _aiRepo.IsConversationOwnedByUserAsync(request.ConversationId.Value, userId))
                return Forbid();

            try
            {
                var response = await _orchestrator.ProcessUserQueryAsync(
                    userId, companyId, request.UserLocale, request);
                return Ok(response);
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { message = $"AI Analiz Hatası: {ex.Message}" });
            }
        }

        [HttpGet("conversations/{factoryId:int}")]
        public async Task<ActionResult<List<AiConversationDto>>> GetConversations(int factoryId)
        {
            var (userId, companyId, isSuperAdmin) = GetUserClaims();
            if (!await _aiRepo.UserCanAccessFactoryAsync(userId, companyId, factoryId, isSuperAdmin))
                return Forbid();

            return Ok(await _aiRepo.GetUserConversationsAsync(userId, factoryId));
        }

        [HttpGet("messages/{conversationId:int}")]
        public async Task<ActionResult<List<AiMessageDto>>> GetMessages(int conversationId)
        {
            var (userId, _, _) = GetUserClaims();
            if (!await _aiRepo.IsConversationOwnedByUserAsync(conversationId, userId))
                return Forbid();

            return Ok(await _aiRepo.GetRecentMessagesAsync(conversationId, limit: 50));
        }

        [HttpPost("pin-widget")]
        public async Task<ActionResult<int>> PinWidget([FromBody] PinWidgetRequest request)
        {
            var (userId, companyId, isSuperAdmin) = GetUserClaims();
            if (!await _aiRepo.UserCanAccessFactoryAsync(userId, companyId, request.FactoryId, isSuperAdmin))
                return Forbid();

            int id = await _aiRepo.PinWidgetAsync(userId, request);
            return Ok(id);
        }

        [HttpGet("my-widgets/{factoryId:int}")]
        public async Task<ActionResult<List<UserDashboardWidgetDto>>> GetMyWidgets(int factoryId)
        {
            var (userId, companyId, isSuperAdmin) = GetUserClaims();
            if (!await _aiRepo.UserCanAccessFactoryAsync(userId, companyId, factoryId, isSuperAdmin))
                return Forbid();

            return Ok(await _aiRepo.GetUserWidgetsAsync(userId, factoryId));
        }

        [HttpDelete("my-widgets/{widgetId:int}")]
        public async Task<IActionResult> DeleteWidget(int widgetId)
        {
            var (userId, _, _) = GetUserClaims();
            await _aiRepo.DeleteUserWidgetAsync(widgetId, userId);
            return NoContent();
        }
    }
}