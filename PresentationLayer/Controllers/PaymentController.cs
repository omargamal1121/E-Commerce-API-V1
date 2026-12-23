using Application.DtoModels.PaymentDtos;
using Application.DtoModels.Responses;
using Application.ErrorHnadling;
using Application.Services.PaymentServices;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using System.Security.Claims;

namespace E_Commerce.Controllers
{
	[ApiController]
	[Route("api/[controller]")]
	public class PaymentController : BaseController
	{
		private readonly IPaymentServices _paymentServices;
		private readonly ILogger<PaymentController> _logger;

		public PaymentController(IPaymentServices paymentServices, ILogger<PaymentController> logger)
		{
			_paymentServices = paymentServices;
			_logger = logger;
		}

		/// <summary>
		/// Create payment for order (RESTful)
		/// POST /api/payment
		/// </summary>
		[EnableRateLimiting("payment")]
		[HttpPost]
		[AllowAnonymous]
		public async Task<ActionResult<ApiResponse<PaymentResponseDto>>> CreatePayment([FromBody] CreatePaymentRequestDto paymentRequest)
		{
			try
			{
				if (!ModelState.IsValid)
				{
					var errors = GetModelErrors();
					_logger.LogWarning($"ModelState errors: {string.Join(", ", errors)}");
					return BadRequest(ApiResponse<PaymentResponseDto>.CreateErrorResponse("Invalid Data", new ErrorResponse("Invalid Data", errors), 400));
				}

				_logger.LogInformation($"Executing CreatePayment for order: {paymentRequest.OrderNumber}");
				var userId = GetUserId();
				var result = await _paymentServices.CreatePaymentMethod(paymentRequest.OrderNumber, paymentRequest.PaymentDetails,userId);
				return HandleResult(result, nameof(CreatePayment),  result.Data?.Paymentid );
			}
			catch (Exception ex)
			{
				_logger.LogError($"Error in CreatePayment: {ex.Message}");
				return StatusCode(500, ApiResponse<PaymentResponseDto>.CreateErrorResponse("Server Error", new ErrorResponse("Server Error", "An error occurred while creating the payment"), 500));
			}
		}

		/// <summary>
		/// Initiate payment or COD confirmation for an order (uses Order.PaymentType)
		/// POST /api/payment/checkout
		/// </summary>
		[EnableRateLimiting("payment")]
		[HttpPost("checkout")]
		[AllowAnonymous]
		public async Task<ActionResult<ApiResponse<PaymentResponseDto>>> Checkout([FromBody] CreateOrderPaymentDto paymentRequest)
		{
			try
			{
				if (!ModelState.IsValid)
				{
					var errors = GetModelErrors();
					_logger.LogWarning($"ModelState errors: {string.Join(", ", errors)}");
					return BadRequest(ApiResponse<PaymentResponseDto>.CreateErrorResponse("Invalid Data", new ErrorResponse("Invalid Data", errors), 400));
				}

				_logger.LogInformation("Executing Checkout for order: {OrderNumber}", paymentRequest.OrderNumber);
				var userId = GetUserId();
				var result = await _paymentServices.CreateOrderPaymentAsync(paymentRequest.OrderNumber, paymentRequest.Currency, paymentRequest.Notes, userId);
				return HandleResult(result, nameof(Checkout), result.Data?.Paymentid);
			}
			catch (Exception ex)
			{
				_logger.LogError($"Error in Checkout: {ex.Message}");
				return StatusCode(500, ApiResponse<PaymentResponseDto>.CreateErrorResponse("Server Error", new ErrorResponse("Server Error", "An error occurred while creating the payment"), 500));
			}
		}

		/// <summary>
		/// Create payment for order using payment method ID (RESTful)
		/// POST /api/payment/by-method-id
		/// </summary>
		[EnableRateLimiting("payment")]
		[HttpPost("by-method-id")]
		[AllowAnonymous]
		public async Task<ActionResult<ApiResponse<PaymentResponseDto>>> CreatePaymentByMethodId([FromBody] CreatePaymentByMethodIdRequestDto paymentRequest)
		{
			try
			{
				if (!ModelState.IsValid)
				{
					var errors = GetModelErrors();
					_logger.LogWarning($"ModelState errors: {string.Join(", ", errors)}");
					return BadRequest(ApiResponse<PaymentResponseDto>.CreateErrorResponse("Invalid Data", new ErrorResponse("Invalid Data", errors), 400));
				}

				_logger.LogInformation("Executing CreatePaymentByMethodId for order: {OrderNumber}", paymentRequest.OrderNumber);
				var userId = GetUserId();
				var result = await _paymentServices.CreatePaymentByMethodId(paymentRequest.OrderNumber, paymentRequest.PaymentDetails, userId);
				return HandleResult(result, nameof(CreatePaymentByMethodId), result.Data?.Paymentid);
			}
			catch (Exception ex)
			{
				_logger.LogError($"Error in CreatePaymentByMethodId: {ex.Message}");
				return StatusCode(500, ApiResponse<PaymentResponseDto>.CreateErrorResponse("Server Error", new ErrorResponse("Server Error", "An error occurred while creating the payment"), 500));
			}
		}

		///// <summary>
		///// Get payment by ID (RESTful)
		///// GET /api/payment/{paymentId}
		///// </summary>
		//[HttpGet("{paymentId}")]
		//[Authorize(Roles = "Customer,Admin")]
		//public async Task<ActionResult<ApiResponse<PaymentResponseDto>>> GetPayment(int paymentId)
		//{
		//	try
		//	{
		//		_logger.LogInformation($"Executing GetPayment for ID: {paymentId}");
		//		var userId = GetUserId();
		//		var result = await _paymentServices.GetPaymentByIdAsync(paymentId, userId);
		//		return HandleResult(result);
		//	}
		//	catch (Exception ex)
		//	{
		//		_logger.LogError($"Error in GetPayment: {ex.Message}");
		//		return StatusCode(500, ApiResponse<PaymentResponseDto>.CreateErrorResponse("Server Error", new ErrorResponse("Server Error", "An error occurred while retrieving the payment"), 500));
		//	}
		//}

		///// <summary>
		///// Get payments with filtering (RESTful)
		///// GET /api/payment?orderId={orderId}&userId={userId}&status={status}
		///// </summary>
		//[HttpGet]
		//[Authorize(Roles = "Customer,Admin")]
		//public async Task<ActionResult<ApiResponse<List<PaymentResponseDto>>>> GetPayments(
		//	[FromQuery] string? orderId = null,
		//	[FromQuery] string? userId = null,
		//	[FromQuery] string? status = null,
		//	[FromQuery] int page = 1,
		//	[FromQuery] int pageSize = 10)
		//{
		//	try
		//	{
		//		if (page <= 0 || pageSize <= 0)
		//		{
		//			return BadRequest(ApiResponse<List<PaymentResponseDto>>.CreateErrorResponse("Invalid pagination", new ErrorResponse("Invalid Data", "Page and pageSize must be greater than 0"), 400));
		//		}

		//		var role = GetUserRole();
		//		var effectiveUserId = role == "Admin" ? userId : GetUserId();

		//		_logger.LogInformation($"Executing GetPayments: orderId: {orderId}, userId: {effectiveUserId}, status: {status}");
		//		var result = await _paymentServices.GetPaymentsAsync(orderId, effectiveUserId, status, page, pageSize);
		//		return HandleResult(result);
		//	}
		//	catch (Exception ex)
		//	{
		//		_logger.LogError($"Error in GetPayments: {ex.Message}");
		//		return StatusCode(500, ApiResponse<List<PaymentResponseDto>>.CreateErrorResponse("Server Error", new ErrorResponse("Server Error", "An error occurred while retrieving payments"), 500));
		//	}
		//}

		///// <summary>
		///// Update payment status (RESTful)
		///// PUT /api/payment/{paymentId}/status
		///// </summary>
		//[HttpPut("{paymentId}/status")]
		//[Authorize(Roles = "Admin")]
		//public async Task<ActionResult<ApiResponse<PaymentResponseDto>>> UpdatePaymentStatus(string paymentId, [FromBody] UpdatePaymentStatusRequest request)
		//{
		//	try
		//	{
		//		if (!ModelState.IsValid)
		//		{
		//			var errors = GetModelErrors();
		//			_logger.LogWarning($"ModelState errors: {string.Join(", ", errors)}");
		//			return BadRequest(ApiResponse<PaymentResponseDto>.CreateErrorResponse("Invalid Data", new ErrorResponse("Invalid Data", errors), 400));
		//		}

		//		_logger.LogInformation($"Executing UpdatePaymentStatus for ID: {paymentId}");
		//		var userId = GetUserId();
		//		var result = await _paymentServices.UpdatePaymentStatusAsync(paymentId, request.Status, userId);
		//		return HandleResult(result);
		//	}
		//	catch (Exception ex)
		//	{
		//		_logger.LogError($"Error in UpdatePaymentStatus: {ex.Message}");
		//		return StatusCode(500, ApiResponse<PaymentResponseDto>.CreateErrorResponse("Server Error", new ErrorResponse("Server Error", "An error occurred while updating payment status"), 500));
		//	}
		//}

		/// <summary>
		/// Update cash on delivery payment to paid (RESTful)
		/// PUT /api/payment/cash-on-delivery/pay
		/// </summary>
		[HttpPut("cash-on-delivery/pay")]
		[Authorize(Roles = "Admin,SuperAdmin")]
		public async Task<ActionResult<ApiResponse<int>>> UpdateCashOnDeliveryPaymentToPaid([FromBody] UpdateCashOnDeliveryPaymentDto request)
		{
			try
			{
				if (!ModelState.IsValid)
				{
					var errors = GetModelErrors();
					_logger.LogWarning($"ModelState errors: {string.Join(", ", errors)}");
					return BadRequest(ApiResponse<int>.CreateErrorResponse("Invalid Data", new ErrorResponse("Invalid Data", errors), 400));
				}

				_logger.LogInformation($"Executing UpdateCashOnDeliveryPaymentToPaid for payment ID: {request.PaymentId}");
				var result = await _paymentServices.UpdateCashOnDeliveryPaymentToPaid(request.PaymentId, request.TransactionId);
				return HandleResult(result);
			}
			catch (Exception ex)
			{
				_logger.LogError($"Error in UpdateCashOnDeliveryPaymentToPaid: {ex.Message}");
				return StatusCode(500, ApiResponse<int>.CreateErrorResponse("Server Error", new ErrorResponse("Server Error", "An error occurred while updating payment status"), 500));
			}
		}

		#region Helper Methods

	
		private string GetUserRole()
		{
			return User.FindFirst(ClaimTypes.Role)?.Value ?? "User";
		}
		protected new string? GetUserId() =>
		 HttpContext?.Items?["UserId"]?.ToString();




		#endregion
	}
}

// Supporting DTOs for the PaymentController
public class CreatePaymentRequestDto
{
	public string OrderNumber { get; set; } = string.Empty;
	public CreatePaymentOfCustomer PaymentDetails { get; set; } = new();
}

public class CreatePaymentByMethodIdRequestDto
{
	public string OrderNumber { get; set; } = string.Empty;
	public CreatePaymentByMethodIdDto PaymentDetails { get; set; } = new();
}
