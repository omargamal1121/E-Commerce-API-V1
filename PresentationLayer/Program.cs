using Application.DtoModels.Responses;
using Application.ErrorHnadling;
using Application.Factory.CustomersFactory;
using Application.Interfaces;
using Application.Services.BackgroundServices;
using Application.Services.CacheServices;
using Application.Services.CustomerAddressServices;
using Application.Services.Externallogin;
using Application.Services.HangFireAuth;
using Application.Services.ImageServices;
using Domain.Models;
using E_Commerce.LinkBuilders;
using E_Commerce.Middleware;
using E_Commerce.Registration.AccountServices;
using E_Commerce.Registration.CartServices;
using E_Commerce.Registration.CategoryServices;
using E_Commerce.Registration.DiscountServices;
using E_Commerce.Registration.Infrastructure;
using E_Commerce.Registration.OrderServices;
using E_Commerce.Registration.PaymentServices;
using E_Commerce.Registration.ProductServices;
using E_Commerce.Registration.PromoCodeServices;
using E_Commerce.Registration.WareHouseServices;
using Hangfire;
using Hangfire.MySql;
using Infrastructure.Context;
using Infrastructure.Interfaces;
using Infrastructure.Repository;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using Microsoft.OpenApi.Models;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using Serilog;
using Serilog.Configuration;
using Serilog.Events;
using Serilog.Sinks.Email;
using SixLabors.ImageSharp.Memory;
using StackExchange.Redis;
using System.Text;
using System.Threading.RateLimiting;

namespace E_Commerce
{
	public class Program
	{
		// Maximum request body size: 16 MB (5 images * 3 MB + multipart overhead; matches web.config maxAllowedContentLength)
		private const long MaxBodyBytes = 16 * 1024 * 1024;

		public static async Task Main(string[] args)
		{
			var builder = WebApplication.CreateBuilder(new WebApplicationOptions
			{
				Args = args,
				WebRootPath = "wwwroot"
			});

			// Configure ImageSharp memory allocator to cap memory usage (80 MB for low-RAM hosting)
			if (builder.Configuration.GetValue<bool>("Images:EnableProcessing"))
			{
				SixLabors.ImageSharp.Configuration.Default.MemoryAllocator = MemoryAllocator.Create(
					new MemoryAllocatorOptions { AllocationLimitMegabytes = 80 });
			}

			// Configure request body size limits for Kestrel
			builder.WebHost.ConfigureKestrel(o => o.Limits.MaxRequestBodySize = MaxBodyBytes);

			// Configure request body size limits for IIS
			builder.Services.Configure<IISServerOptions>(o => o.MaxRequestBodySize = MaxBodyBytes);

			// Configure form options (multipart uploads)
			builder.Services.Configure<FormOptions>(o =>
			{
				o.MultipartBodyLengthLimit = MaxBodyBytes;
				o.MultipartHeadersLengthLimit = 16 * 1024;
				o.ValueCountLimit = 50;
			});
			builder
				.Services.AddControllers()
				.AddNewtonsoftJson(options =>
				{
					options.SerializerSettings.ReferenceLoopHandling =
						ReferenceLoopHandling.Serialize;
					options.SerializerSettings.Converters.Add(new StringEnumConverter());

				})
				.ConfigureApiBehaviorOptions(options =>
					options.SuppressModelStateInvalidFilter = true
				);
			builder.Services.Configure<Microsoft.AspNetCore.Http.Json.JsonOptions>(options =>
			{
				options.SerializerOptions.Converters.Clear(); 
			});
			Log.Logger = new LoggerConfiguration()
			.MinimumLevel.Information()
			.MinimumLevel.Override("Microsoft", Serilog.Events.LogEventLevel.Warning)
			.MinimumLevel.Override("Microsoft.Hosting.Lifetime", Serilog.Events.LogEventLevel.Information)
			.MinimumLevel.Override("Microsoft.EntityFrameworkCore.Database.Command", Serilog.Events.LogEventLevel.Warning)
			.MinimumLevel.Override("System.Net.Http.HttpClient", Serilog.Events.LogEventLevel.Warning)
			.MinimumLevel.Override("Hangfire", Serilog.Events.LogEventLevel.Warning)
			.Enrich.FromLogContext()
			 .WriteTo.Console()
			 .WriteTo.File("Logs/log.txt", rollingInterval: RollingInterval.Day)
			 //.WriteTo.Email(
				//builder.Configuration["Brevo:SenderEmail"], 
				//builder.Configuration["ErrorMail"],
				//LogEventLevel.Error, 
				//new BatchingOptions
				//{
				//	BatchSizeLimit = 50,
				//	BufferingTimeLimit = TimeSpan.FromMinutes(2),
				//	QueueLimit = 1000
				//}


				//)
			 .CreateLogger();

			builder.Host.UseSerilog();
            builder.Services.AddHealthChecks();

  
            builder.Services.AddHttpContextAccessor();

			// Add Service Registrations
			builder.Services.AddCategoryServices();
			builder.Services.AddInfrastructureServices();
			builder.Services.AddCartServices();
			builder.Services.AddDiscountServices();
			builder.Services.AddPaymentServices();
			builder.Services.AddScoped<ICustomerFactory, CustomerFactory>();
			builder.Services.AddProductServices();
			builder.Services.AddAccountServices();
			builder.Services.AddOrderServices();
			builder.Services.AddWareHouseServices();
			builder.Services.AddPromoCodeServices();
            builder.Services.AddScoped<IExtrenalLoginService,ExtrenalLoginService>();

            // Add Link Builders
            builder.Services.AddTransient<ICategoryLinkBuilder, CategoryLinkBuilder>();
			builder.Services.AddTransient<IProductLinkBuilder, ProductLinkBuilder>();
			builder.Services.AddTransient<IAccountLinkBuilder, AccountLinkBuilder>();
			//builder.Services.AddTransient<IWareHouseLinkBuilder, WareHouseLinkBuilder>();
			builder.Services.AddTransient<ISubCategoryLinkBuilder, SubCategoryLinkBuilder>();

            // Mappers
            builder.Services.AddScoped<ICustomerAddressMapper, CustomerAddressMapper>();

			builder
				.Services.AddIdentity<Customer, IdentityRole>(options =>
				{
					var passwordPolicy = builder.Configuration.GetSection("Security:PasswordPolicy");
					options.Password.RequireDigit = passwordPolicy.GetValue<bool>("RequireDigit", true);
					options.Password.RequireLowercase = passwordPolicy.GetValue<bool>("RequireLowercase", true);
					options.Password.RequireUppercase = passwordPolicy.GetValue<bool>("RequireUppercase", true);
					options.Password.RequireNonAlphanumeric = passwordPolicy.GetValue<bool>("RequireNonAlphanumeric", true);
					options.Password.RequiredLength = passwordPolicy.GetValue<int>("RequiredLength", 8);
					options.Password.RequiredUniqueChars = passwordPolicy.GetValue<int>("RequiredUniqueChars", 4);
					var lockoutPolicy = builder.Configuration.GetSection("Security:LockoutPolicy");

					options.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(
						lockoutPolicy.GetValue<int>("LockoutDurationMinutes", 15)
					);
					options.Lockout.MaxFailedAccessAttempts = lockoutPolicy.GetValue<int>("MaxFailedAttempts", 5);
					options.Lockout.AllowedForNewUsers = true;
					options.User.RequireUniqueEmail = false;
					options.SignIn.RequireConfirmedPhoneNumber= true;
					
				})
				.AddEntityFrameworkStores<AppDbContext>()
				.AddDefaultTokenProviders();
			// ImageKit image storage (replaces Cloudinary). Registers IImageStorageService,
			// IImageCompressor (ImageSharp), ImageKitClient, ImageKitSettings, and IImagesServices.
			builder.Services.AddImageStorage(builder.Configuration);
			builder.Services.AddScoped<IImageRepository, ImageRepository>();
			builder.Services.AddResponseCaching(options =>
			{
				options.SizeLimit = 10 * 1024 * 1024; // 10 MB
				options.MaximumBodySize = 512 * 1024; // 512 KB
			});
			// Cloudinary registration removed — superseded by AddImageStorage()

			builder.Services.AddDataProtection()
				.SetApplicationName("RandS-API")
				.PersistKeysToDbContext<AppDbContext>();

			var cacheProvider = builder.Configuration.GetValue<string>("Cache:Provider") ?? "Memory";

			if (string.Equals(cacheProvider, "Redis", StringComparison.OrdinalIgnoreCase))
			{
				var redisUrl = builder.Configuration.GetSection("ConnectionStrings:Redis_EU").Value
					?? throw new Exception("Redis connection string is missing");

				var config = new ConfigurationOptions
				{
					AbortOnConnectFail = false,
					ConnectTimeout = 2000,
					SyncTimeout = 1000,
					AsyncTimeout = 1000
				};

				if (redisUrl.StartsWith("redis://", StringComparison.OrdinalIgnoreCase) ||
					redisUrl.StartsWith("rediss://", StringComparison.OrdinalIgnoreCase))
				{
					// External Redis (e.g. Upstash) — parse URI for host, password, and TLS
					var uri = new Uri(redisUrl);
					config.EndPoints.Add($"{uri.Host}:{uri.Port}");
					config.Password = uri.UserInfo.Split(':')[1];
					config.Ssl = redisUrl.StartsWith("rediss://", StringComparison.OrdinalIgnoreCase);
				}
				else
				{
					// Local Redis (e.g. Docker) — plain host:port, no auth, no TLS
					config.EndPoints.Add(redisUrl);
				}

				builder.Services.AddSingleton<IConnectionMultiplexer>(
					ConnectionMultiplexer.Connect(config)
				);

				builder.Services.AddSingleton<ICacheManager, CacheManager>();
			}
			else
			{
				builder.Services.AddMemoryCache();
				builder.Services.AddSingleton<ICacheManager, InMemoryCacheManager>();
			}
			var connectionString = builder.Configuration.GetConnectionString("DBbyMonster");
			builder.Services.AddDbContext<AppDbContext>(
				(provider, options) =>
				{
					options.UseMySql(
						connectionString,
						ServerVersion.AutoDetect(connectionString),
						mySqlOptions => mySqlOptions.UseQuerySplittingBehavior(QuerySplittingBehavior.SplitQuery)
					);
				}
			);
			builder.Services.AddHangfire(config =>
				config.UseStorage(
					new MySqlStorage(
						builder.Configuration.GetConnectionString("DBbyMonster"),
						new MySqlStorageOptions
						{
							TablesPrefix = "Hangfire_",
							QueuePollInterval = TimeSpan.FromSeconds(10),
						}
					)
				)
			);
			builder.Services.AddHangfireServer(o =>
			{
				o.WorkerCount = 2;
			});
			builder.Services.AddCors(options =>
			{
				options.AddPolicy(
					"MyPolicy",
					Options =>
					{
						Options.AllowAnyHeader().AllowAnyMethod().WithOrigins("https://r-and-s-admin.vercel.app", "https://r-and-s-one.vercel.app", "http://localhost:5173", "http://localhost:5174").AllowCredentials();

                    }
				);
			});
			builder.Services.AddRateLimiter( options =>
			{

				options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(context =>
					RateLimitPartition.GetFixedWindowLimiter(
						partitionKey: context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
						factory: _ => new FixedWindowRateLimiterOptions
						{
							PermitLimit = 250,
							Window = TimeSpan.FromMinutes(1),
							AutoReplenishment = true
						}));

				options.AddPolicy("login", context =>
					RateLimitPartition.GetSlidingWindowLimiter(
						partitionKey: context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
						factory: _ => new SlidingWindowRateLimiterOptions
						{
							PermitLimit = 15,
							SegmentsPerWindow = 3,
							Window = TimeSpan.FromMinutes(1),
							AutoReplenishment = true
						}));


				options.AddPolicy("register", context =>
					RateLimitPartition.GetSlidingWindowLimiter(
						partitionKey: context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
						factory: _ => new SlidingWindowRateLimiterOptions
						{
							PermitLimit = 6,
							SegmentsPerWindow = 3,
							Window = TimeSpan.FromMinutes(1),
							AutoReplenishment = true
						}));

				options.AddPolicy("reset", context =>
					RateLimitPartition.GetSlidingWindowLimiter(
						partitionKey: context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
						factory: _ => new SlidingWindowRateLimiterOptions
						{
							PermitLimit = 6,
							SegmentsPerWindow = 3,
							Window = TimeSpan.FromMinutes(1),
							AutoReplenishment = true
						}));

				options.AddPolicy("payment", context =>
					RateLimitPartition.GetSlidingWindowLimiter(
						partitionKey: context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
						factory: _ => new SlidingWindowRateLimiterOptions
						{
							PermitLimit = 10,
							SegmentsPerWindow = 2,
							Window = TimeSpan.FromMinutes(1),
							AutoReplenishment = true
						}));

				options.AddPolicy("refresh-token", context =>
					RateLimitPartition.GetSlidingWindowLimiter(
						partitionKey: context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
						factory: _ => new SlidingWindowRateLimiterOptions
						{
							PermitLimit = 15,
							SegmentsPerWindow = 3,
							Window = TimeSpan.FromMinutes(1),
							AutoReplenishment = true
						}));

				options.AddPolicy("promo-validate", context =>
					RateLimitPartition.GetSlidingWindowLimiter(
						partitionKey: context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
						factory: _ => new SlidingWindowRateLimiterOptions
						{
							PermitLimit = 10,
							SegmentsPerWindow = 2,
							Window = TimeSpan.FromMinutes(1),
							AutoReplenishment = true
						}));
				options.OnRejected = async (context, token) =>
				{
					context.HttpContext.Response.StatusCode = 429;
					context.HttpContext.Response.ContentType = "application/json";

					var response = ApiResponse<string>.CreateErrorResponse("Error", new ErrorResponse("Requests", "Too many request"), 429);
					await context.HttpContext.Response.WriteAsync(
						JsonConvert.SerializeObject(response),
						token
					);

				};
			});
			builder.Services.AddEndpointsApiExplorer();
			builder.Services.AddSwaggerGen(c =>
			{
				c.SwaggerDoc("v1", new OpenApiInfo { Title = "My API", Version = "v1" });

				var securityScheme = new OpenApiSecurityScheme
				{
					Name = "Authorization",
					Description = "Enter JWT Bearer token",
					Type = SecuritySchemeType.Http,
					Scheme = "bearer",
					BearerFormat = "JWT",
					In = ParameterLocation.Header,
					Reference = new OpenApiReference
					{
						Type = ReferenceType.SecurityScheme,
						Id = "Bearer",
					},
				};

				c.AddSecurityDefinition("Bearer", securityScheme);

				var securityRequirement = new OpenApiSecurityRequirement
				{
					{ securityScheme, new[] { "Bearer" } },
				};

				c.AddSecurityRequirement(securityRequirement);
			});
			builder
				.Services.AddAuthentication(options =>
				{
					options.DefaultScheme = JwtBearerDefaults.AuthenticationScheme;
					options.DefaultChallengeScheme = JwtBearerDefaults.AuthenticationScheme;
					options.DefaultAuthenticateScheme = JwtBearerDefaults.AuthenticationScheme;
				}).AddCookie( options =>
                {
                    options.Cookie.SameSite = SameSiteMode.None;
                    options.Cookie.SecurePolicy = CookieSecurePolicy.Always; 
                    options.Cookie.HttpOnly = true;
                    options.ExpireTimeSpan = TimeSpan.FromMinutes(10); 
			
                }).AddGoogle(o=>
				{
					o.ClientId = builder.Configuration["Security:ExternalServices:Google:ClientId"] ??throw new Exception("ClientId missing");
					o.ClientSecret = builder.Configuration["Security:ExternalServices:Google:ClientSecret"] ?? throw new Exception("ClientSecret missing");
                })
                .AddJwtBearer(options =>
				{
					options.SaveToken = true;
					options.RequireHttpsMetadata = false;
					options.TokenValidationParameters = new TokenValidationParameters
					{
						ValidateIssuer = true,
						ValidIssuer = builder.Configuration["Jwt:Issuer"],
						ValidateAudience = true,
						ValidAudience = builder.Configuration["Jwt:Audience"],
						ValidateIssuerSigningKey = true,
						IssuerSigningKey = new SymmetricSecurityKey(
							Encoding.UTF8.GetBytes(
								builder.Configuration["Jwt:Key"]
									?? throw new Exception("Key is missing")
							)
						),
						ValidateLifetime = true,
					};
				});

			var app = builder.Build();
			app.UseMiddleware<GlobalExceptionHandlerMiddleware>();

			app.Lifetime.ApplicationStopping.Register(() =>
			{
				var p = System.Diagnostics.Process.GetCurrentProcess();
				Log.Warning("Stopping. PrivateMB={Private} WorkingSetMB={WS} Uptime={Uptime} Stack={Stack}",
					p.PrivateMemorySize64 / 1024 / 1024,
					p.WorkingSet64 / 1024 / 1024,
					DateTime.Now - p.StartTime,
					Environment.StackTrace);
			});
			AppDomain.CurrentDomain.UnhandledException += (_, e) =>
			Log.Fatal(e.ExceptionObject as Exception, "Unhandled exception");


			app.UseHttpsRedirection();
			app.UseSerilogRequestLogging(options =>
			{
				options.GetLevel = (httpContext, elapsed, ex) =>
				{
					if ((httpContext.Request.Path.StartsWithSegments("/swagger") || httpContext.Request.Path == "/health"))
						return LogEventLevel.Verbose;

					if (ex != null || httpContext.Response.StatusCode >= 500)
						return Serilog.Events.LogEventLevel.Error;
					if (httpContext.Response.StatusCode >= 400)
						return Serilog.Events.LogEventLevel.Warning;
					return Serilog.Events.LogEventLevel.Information;
				};
			});
			if (app.Environment.IsDevelopment() || builder.Configuration.GetValue<bool>("Swagger:EnableInProduction"))
			{
				app.UseSwagger();
				app.UseSwaggerUI();
			}




			using (var scope = app.Services.CreateScope())
			{
				var services = scope.ServiceProvider;
				var dbContext = services.GetRequiredService<AppDbContext>();

				dbContext.Database.Migrate();
			//	await DataSeeder.SeedDataAsync(services);

			}

			app.UseRouting();
            app.UseCors("MyPolicy");
			app.UseRateLimiter();
            app.UseAuthentication();
            app.UseAuthorization();
            app.UseUserAuthentication();
			//app.UseMiddleware<SecurityStampMiddleware>();
			var webRoot = app.Environment.WebRootPath;
			if (!string.IsNullOrEmpty(webRoot))
			{
				if (!Directory.Exists(webRoot))
				{
					try
					{
						Directory.CreateDirectory(webRoot);
					}
					catch
					{
						// Ignore if permissions prevent creation
					}
				}

				if (Directory.Exists(webRoot))
				{
					app.UseStaticFiles();
				}
			}
			app.UseResponseCaching();
            app.UseHangfireDashboard("/hangfire", new DashboardOptions
            {
                Authorization = new[] { new HangfireAuthFilter(builder.Configuration) }
            });
		
			app.UseEndpoints(endpoints =>
			{
				endpoints.MapControllers();
			});
            app.MapHealthChecks("/health");
			try
			{
				 await	app.RunAsync();
			}
			catch (Exception ex)
			{
				Log.Fatal(ex, "Host terminated unexpectedly");
				throw;
			}
			finally
			{
				Log.CloseAndFlush();
			}
		}
	}
}
