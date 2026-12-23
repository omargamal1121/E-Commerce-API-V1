using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Serialization;
using Application.DtoModels.PaymentDtos;
using Application.Interfaces;
using Domain.Enums;
using Domain.Models;
using Infrastructure.Interfaces;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Application.Services.PayMobServices
{
    public interface IPaymobIntentionService
    {
        Task<Result<PaymobIntentionResult>> CreateIntentionAsync(CreatePayment dto, int expiresInSeconds);
        Task<Result<string>> BuildCheckoutUrlAsync(string clientSecret);
        Task<string> GetActiveMethodsSignatureAsync();
    }

    public class PaymobIntentionResult
    {
        public string IntentionId { get; set; } = string.Empty;
        public long PaymobOrderId { get; set; }
        public string ClientSecret { get; set; } = string.Empty;
        public string CheckoutUrl { get; set; } = string.Empty;
        public DateTime ExpiresAtUtc { get; set; }
        public string PaymentMethodsSignature { get; set; } = string.Empty;
    }

    public class PaymobIntentionService : IPaymobIntentionService
    {
        private const string BaseUrl = "https://accept.paymob.com";

        private readonly HttpClient _httpClient;
        private readonly IUnitOfWork _unitOfWork;
        private readonly UserManager<Customer> _userManager;
        private readonly IConfiguration _configuration;
        private readonly ILogger<PaymobIntentionService> _logger;

        public PaymobIntentionService(
            HttpClient httpClient,
            IUnitOfWork unitOfWork,
            UserManager<Customer> userManager,
            IConfiguration configuration,
            ILogger<PaymobIntentionService> logger)
        {
            _httpClient = httpClient;
            _unitOfWork = unitOfWork;
            _userManager = userManager;
            _configuration = configuration;
            _logger = logger;
        }

        public async Task<Result<PaymobIntentionResult>> CreateIntentionAsync(CreatePayment dto, int expiresInSeconds)
        {
            if (dto == null)
                return Result<PaymobIntentionResult>.Fail("Invalid payment request", 400);

            if (expiresInSeconds <= 0)
                return Result<PaymobIntentionResult>.Fail("Order has expired.", 400);

            try
            {
                var provider = await GetProviderAsync();
                if (string.IsNullOrWhiteSpace(provider?.SecretKey) || string.IsNullOrWhiteSpace(provider.PublicKey))
                {
                    _logger.LogError("Paymob secret key or public key is not configured");
                    return Result<PaymobIntentionResult>.Fail("Payment provider not configured", 500);
                }

                var rawIntegrationIds = await _unitOfWork.Repository<PaymentMethod>()
                    .GetAll()
                    .Where(p => p.IsActive && p.DeletedAt == null && p.PaymentProviders.Provider == PaymentProviderEnums.Paymob)
                    .OrderBy(p => p.Id)
                    .Select(p => p.IntegrationId)
                    .ToListAsync();

                var integrationIds = new List<int>();
                foreach (var rawId in rawIntegrationIds)
                {
                    if (int.TryParse(rawId, out var id))
                        integrationIds.Add(id);
                }

                if (integrationIds.Count == 0)
                    return Result<PaymobIntentionResult>.Fail("No active Paymob payment methods configured", 400);

                Customer? user = null;
                if (!string.IsNullOrEmpty(dto.CustomerId))
                    user = await _userManager.FindByIdAsync(dto.CustomerId);

                var phone = user?.PhoneNumber ?? dto.PhoneNumber;
                if (string.IsNullOrWhiteSpace(phone))
                    return Result<PaymobIntentionResult>.Fail("Phone number is required", 400);

                var nameParts = (user?.Name ?? dto.CustomerName ?? string.Empty)
                    .Split(' ', StringSplitOptions.RemoveEmptyEntries);

                var email = user?.Email ?? dto.Email;
                if (string.IsNullOrWhiteSpace(email))
                    email = $"guest_{phone}@example.com";

                var body = new
                {
                    amount = (int)Math.Round(dto.Amount * 100, MidpointRounding.AwayFromZero),
                    currency = string.IsNullOrWhiteSpace(dto.Currency) ? "EGP" : dto.Currency,
                    payment_methods = integrationIds,
                    billing_data = new
                    {
                        first_name = nameParts.FirstOrDefault() ?? "NA",
                        last_name = nameParts.Length > 1 ? string.Join(' ', nameParts.Skip(1)) : "NA",
                        email,
                        phone_number = phone,
                        street = string.IsNullOrWhiteSpace(dto.Street) ? "NA" : dto.Street,
                        city = dto.City ?? "NA",
                        state = dto.State ?? "NA",
                        country = "EG"
                    },
                    special_reference = dto.Ordernumber,
                    expiration = expiresInSeconds,
                    notification_url = !string.IsNullOrWhiteSpace(provider.NotificationUrl)
                        ? provider.NotificationUrl
                        : _configuration["Security:Paymob:notification_url"],
                    redirection_url = !string.IsNullOrWhiteSpace(provider.RedirectionUrl)
                        ? provider.RedirectionUrl
                        : _configuration["Security:Paymob:redirection_url"]
                };

                using var request = new HttpRequestMessage(HttpMethod.Post, $"{BaseUrl}/v1/intention/")
                {
                    Content = JsonContent.Create(body)
                };
                request.Headers.Authorization = new AuthenticationHeaderValue("Token", provider.SecretKey);

        
                var requestedAt = DateTime.UtcNow;
                using var response = await _httpClient.SendAsync(request);

                if (!response.IsSuccessStatusCode)
                {
                    var error = await response.Content.ReadAsStringAsync();
                    _logger.LogError("Paymob intention failed for {OrderNumber}. Status: {Status}, Response: {Error}",
                        dto.Ordernumber, response.StatusCode, error);
                    return Result<PaymobIntentionResult>.Fail("Failed to initiate payment", 502);
                }

                var intention = await response.Content.ReadFromJsonAsync<IntentionResponse>();
                if (intention == null || string.IsNullOrWhiteSpace(intention.ClientSecret) || intention.OrderId <= 0)
                {
                    _logger.LogError("Invalid Paymob intention response for {OrderNumber}", dto.Ordernumber);
                    return Result<PaymobIntentionResult>.Fail("Failed to initiate payment", 502);
                }

                _logger.LogInformation("Paymob intention {IntentionId} created for {OrderNumber}, Paymob order {PaymobOrderId}",
                    intention.Id, dto.Ordernumber, intention.OrderId);

                return Result<PaymobIntentionResult>.Ok(new PaymobIntentionResult
                {
                    IntentionId = intention.Id,
                    PaymobOrderId = intention.OrderId,
                    ClientSecret = intention.ClientSecret,
                    CheckoutUrl = CheckoutUrl(provider.PublicKey, intention.ClientSecret),
                    ExpiresAtUtc = requestedAt.AddSeconds(expiresInSeconds),
                    PaymentMethodsSignature = BuildMethodsSignature(integrationIds)
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Exception while creating Paymob intention for {OrderNumber}", dto.Ordernumber);
                return Result<PaymobIntentionResult>.Fail("Failed to initiate payment", 500);
            }
        }

        // Use this for a retry: same intention, no new call to Paymob.
        public async Task<Result<string>> BuildCheckoutUrlAsync(string clientSecret)
        {
            var provider = await GetProviderAsync();
            if (string.IsNullOrWhiteSpace(provider?.PublicKey) || string.IsNullOrWhiteSpace(clientSecret))
                return Result<string>.Fail("Payment provider not configured", 500);

            return Result<string>.Ok(CheckoutUrl(provider.PublicKey, clientSecret));
        }

        public async Task<string> GetActiveMethodsSignatureAsync()
        {
            var rawIds = await _unitOfWork.Repository<PaymentMethod>()
                .GetAll()
                .Where(p => p.IsActive && p.DeletedAt == null && p.PaymentProviders.Provider == PaymentProviderEnums.Paymob)
                .Select(p => p.IntegrationId)
                .ToListAsync();

            var parsed = new List<int>();
            foreach (var raw in rawIds)
            {
                if (int.TryParse(raw, out var id))
                    parsed.Add(id);
            }

            return BuildMethodsSignature(parsed);
        }

        private static string BuildMethodsSignature(IEnumerable<int> integrationIds) =>
            string.Join(",", integrationIds.Distinct().OrderBy(id => id));

        private Task<PaymentProvider?> GetProviderAsync() =>
            _unitOfWork.Repository<PaymentProvider>()
                .GetAll()
                .Where(p => p.Provider == PaymentProviderEnums.Paymob)
                .FirstOrDefaultAsync();

        private static string CheckoutUrl(string publicKey, string clientSecret) =>
            $"{BaseUrl}/unifiedcheckout/?publicKey={Uri.EscapeDataString(publicKey)}&clientSecret={Uri.EscapeDataString(clientSecret)}";

        private sealed class IntentionResponse
        {
            [JsonPropertyName("id")]
            public string Id { get; set; } = string.Empty;

            [JsonPropertyName("intention_order_id")]
            public long OrderId { get; set; }

            [JsonPropertyName("client_secret")]
            public string ClientSecret { get; set; } = string.Empty;
        }
    }
}
