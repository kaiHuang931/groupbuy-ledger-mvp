using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using GroupBuyLedger.Api.Data;
using GroupBuyLedger.Api.Domain;
using GroupBuyLedger.Api.Endpoints;
using GroupBuyLedger.Api.Modules;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using Microsoft.OpenApi.Models;

var builder = WebApplication.CreateBuilder(args);

// 1. JSON 序列化設定（Enum 使用可讀字串）與標準化 BadRequest 例外處理
builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.Converters.Add(new JsonStringEnumConverter());
});
builder.Services.Configure<RouteHandlerOptions>(options =>
{
    options.ThrowOnBadRequest = true;
});

// 2. SQLite 連線設定（預設存於 data/groupbuy-ledger.db，可透過環境變數覆寫）
var connectionString = builder.Configuration["DB_CONNECTION_STRING"]
    ?? builder.Configuration.GetConnectionString("DefaultConnection")
    ?? "Data Source=data/groupbuy-ledger.db";

EnsureSqliteDirectoryExists(connectionString);

builder.Services.AddDbContext<LedgerDbContext>(options =>
{
    options.UseSqlite(connectionString);
});

// 3. JWT 簽章密鑰（嚴禁硬編碼於程式碼中）
var jwtSigningKey = builder.Configuration["JWT_SIGNING_KEY"];
var generatedEphemeralKey = false;
if (string.IsNullOrWhiteSpace(jwtSigningKey) || jwtSigningKey.StartsWith("CHANGE_ME", StringComparison.OrdinalIgnoreCase))
{
    if (!builder.Environment.IsDevelopment() && !builder.Environment.IsEnvironment("Testing"))
    {
        throw new InvalidOperationException("正式環境必須設定至少 32 字元以上的 JWT_SIGNING_KEY 環境變數。");
    }

    // 本機開發／測試未設定環境變數時，動態產生一次性隨機密鑰（不寫死在程式碼或 repo）
    jwtSigningKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(48));
    generatedEphemeralKey = true;
}

if (jwtSigningKey.Length < 32)
{
    throw new InvalidOperationException("JWT_SIGNING_KEY 長度至少須為 32 個字元。");
}

var jwtSettings = new JwtSettings(
    Issuer: builder.Configuration["Jwt:Issuer"] ?? "GroupBuyLedger",
    Audience: builder.Configuration["Jwt:Audience"] ?? "GroupBuyLedger.Hosts",
    SigningKey: jwtSigningKey,
    ExpirationMinutes: 120);

builder.Services.AddSingleton(jwtSettings);

builder.Services
    .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidIssuer = jwtSettings.Issuer,
            ValidateAudience = true,
            ValidAudience = jwtSettings.Audience,
            ValidateIssuerSigningKey = true,
            IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwtSettings.SigningKey)),
            ValidateLifetime = true,
            ClockSkew = TimeSpan.FromSeconds(30)
        };
    });

builder.Services.AddAuthorization();

// 4. 註冊深模組
builder.Services.AddScoped<AuthModule>();
builder.Services.AddScoped<CampaignModule>();
builder.Services.AddScoped<OrderLedgerModule>();
builder.Services.AddScoped<ReconciliationModule>();

// 5. Swagger / OpenAPI（含 Bearer Token 互動認證按鈕）
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(options =>
{
    options.SwaggerDoc("v1", new OpenApiInfo
    {
        Title = "GroupBuy Ledger API",
        Version = "v1",
        Description = "社群團購「限量收單與後五碼對帳」防呆引擎 MVP（.NET 8 + SQLite）"
    });

    options.AddSecurityDefinition("Bearer", new OpenApiSecurityScheme
    {
        Name = "Authorization",
        Type = SecuritySchemeType.Http,
        Scheme = "bearer",
        BearerFormat = "JWT",
        In = ParameterLocation.Header,
        Description = "請先呼叫 POST /api/auth/login 取得 accessToken，再直接貼上 Token（免加 Bearer 前綴）。"
    });

    options.AddSecurityRequirement(new OpenApiSecurityRequirement
    {
        {
            new OpenApiSecurityScheme
            {
                Reference = new OpenApiReference { Type = ReferenceType.SecurityScheme, Id = "Bearer" }
            },
            Array.Empty<string>()
        }
    });
});

var app = builder.Build();

if (generatedEphemeralKey)
{
    app.Logger.LogWarning("未設定 JWT_SIGNING_KEY 環境變數，已為本機開發模式動態產生一次性記憶體簽章密鑰（服務重啟後既有 Token 將失效）。");
}

// 6. 基本安全回應標頭（置於最外層並透過 OnStarting 確保正常與錯誤回應皆帶齊安全標頭）
app.Use(async (context, next) =>
{
    context.Response.OnStarting(() =>
    {
        context.Response.Headers["X-Content-Type-Options"] = "nosniff";
        context.Response.Headers["X-Frame-Options"] = "DENY";
        context.Response.Headers["Referrer-Policy"] = "no-referrer";
        return Task.CompletedTask;
    });
    await next();
});

// 7. 全域安全例外處理：將 DomainException 轉為結構化 ProblemDetails，未預期錯誤隱藏堆疊追蹤
app.UseExceptionHandler(exceptionApp =>
{
    exceptionApp.Run(async context =>
    {
        var feature = context.Features.Get<IExceptionHandlerFeature>();
        var ex = feature?.Error;
        var traceId = context.TraceIdentifier;

        if (ex is DomainException domainEx)
        {
            context.Response.StatusCode = domainEx.StatusCode;
            var problem = new ProblemDetails
            {
                Status = domainEx.StatusCode,
                Title = domainEx.ErrorCode,
                Detail = domainEx.Message,
                Instance = context.Request.Path
            };
            problem.Extensions["errorCode"] = domainEx.ErrorCode;
            problem.Extensions["traceId"] = traceId;
            await context.Response.WriteAsJsonAsync(problem);
            return;
        }

        if (ex is BadHttpRequestException)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            var problem = new ProblemDetails
            {
                Status = StatusCodes.Status400BadRequest,
                Title = "INVALID_REQUEST_BODY",
                Detail = "請求格式不正確，請確認 JSON 語法與欄位型別。",
                Instance = context.Request.Path
            };
            problem.Extensions["traceId"] = traceId;
            await context.Response.WriteAsJsonAsync(problem);
            return;
        }

        var logger = context.RequestServices.GetRequiredService<ILogger<Program>>();
        logger.LogError(ex, "未預期的伺服器例外（TraceId: {TraceId}）", traceId);

        context.Response.StatusCode = StatusCodes.Status500InternalServerError;
        var internalProblem = new ProblemDetails
        {
            Status = StatusCodes.Status500InternalServerError,
            Title = "INTERNAL_SERVER_ERROR",
            Detail = "系統處理請求時發生錯誤，請提供 traceId 聯繫管理員。",
            Instance = context.Request.Path
        };
        internalProblem.Extensions["traceId"] = traceId;
        await context.Response.WriteAsJsonAsync(internalProblem);
    });
});

if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI(c =>
    {
        c.SwaggerEndpoint("/swagger/v1/swagger.json", "GroupBuy Ledger API v1");
        c.RoutePrefix = "swagger";
    });
}

app.UseAuthentication();
app.UseAuthorization();

app.MapGet("/health", () => Results.Ok(new { status = "healthy", service = "GroupBuyLedger.Api" }))
    .WithTags("0. Health");

app.MapGroupBuyEndpoints();

// 8. 啟動時初始化資料庫與開發用種子資料
using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<LedgerDbContext>();
    var seedDemoData = app.Environment.IsDevelopment()
        || app.Environment.IsEnvironment("Testing")
        || string.Equals(app.Configuration["SEED_DEMO_DATA"], "true", StringComparison.OrdinalIgnoreCase);

    await SeedData.InitializeAsync(db, seedDemoData);
}

app.Run();

static void EnsureSqliteDirectoryExists(string connStr)
{
    const string prefix = "Data Source=";
    var idx = connStr.IndexOf(prefix, StringComparison.OrdinalIgnoreCase);
    if (idx < 0)
    {
        return;
    }

    var rest = connStr[(idx + prefix.Length)..];
    var endIdx = rest.IndexOf(';');
    var filePath = (endIdx >= 0 ? rest[..endIdx] : rest).Trim();
    if (string.IsNullOrWhiteSpace(filePath) || filePath.Equals(":memory:", StringComparison.OrdinalIgnoreCase))
    {
        return;
    }

    var dir = Path.GetDirectoryName(filePath);
    if (!string.IsNullOrWhiteSpace(dir))
    {
        Directory.CreateDirectory(dir);
    }
}

public partial class Program;
