using Application.Services.PaymentWebhookService;
using Microsoft.AspNetCore.Mvc;
using System.Text;

namespace E_Commerce.Controllers
{
    [ApiController]
    [Route("api/payments/webhook/paymob")]
    public class PaymentWebhookController : ControllerBase
    {
        private readonly ILogger<PaymentWebhookController> _logger;
        private readonly IPaymentWebhookService _paymentWebhookService;

        public PaymentWebhookController(ILogger<PaymentWebhookController> logger, IPaymentWebhookService paymentWebhookService)
        {
            _logger = logger;
            _paymentWebhookService = paymentWebhookService;
        }

        [HttpPost]
        public async Task<IActionResult> Receive([FromQuery] string? hmac)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(hmac))
                {
                    return BadRequest("Missing HMAC parameter");
                }

                using var reader = new StreamReader(Request.Body, Encoding.UTF8);
                string rawBody = await reader.ReadToEndAsync();
                if (string.IsNullOrWhiteSpace(rawBody))
                {
                    return BadRequest("Invalid payload");
                }

                bool success = await _paymentWebhookService.HandlePaymobAsync(rawBody, hmac);

                return success ? Ok() : BadRequest("Webhook processing failed");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error processing PayMob webhook");
                return StatusCode(500);
            }
        }
    }
}


