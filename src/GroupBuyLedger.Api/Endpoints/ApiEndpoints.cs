using System.Security.Claims;
using GroupBuyLedger.Api.Contracts;
using GroupBuyLedger.Api.Modules;
using Microsoft.AspNetCore.Mvc;

namespace GroupBuyLedger.Api.Endpoints;

public static class ApiEndpoints
{
    public static void MapGroupBuyEndpoints(this WebApplication app)
    {
        // ===== 1. 團主認證 =====
        var authGroup = app.MapGroup("/api/auth").WithTags("1. Host Auth（團主登入）");

        authGroup.MapPost("/login", async (
            [FromBody] LoginRequest request,
            AuthModule authModule,
            CancellationToken ct) =>
        {
            var result = await authModule.LoginAsync(request, ct);
            return Results.Ok(result);
        })
        .WithValidation<LoginRequest>()
        .WithSummary("團主登入取得 JWT Token");

        // ===== 2. 團主開團與對帳（需 JWT + 多租戶歸屬隔離）=====
        var hostCampaigns = app.MapGroup("/api/campaigns")
            .RequireAuthorization()
            .WithTags("2. Host Campaigns & Reconciliation（團主開團與防呆對帳）");

        hostCampaigns.MapGet("/", async (
            ClaimsPrincipal user,
            CampaignModule campaignModule,
            CancellationToken ct) =>
        {
            var hostId = EndpointHelpers.GetRequiredHostId(user);
            var list = await campaignModule.GetHostCampaignsAsync(hostId, ct);
            return Results.Ok(list);
        })
        .WithSummary("查詢目前團主建立的所有團購");

        hostCampaigns.MapPost("/", async (
            [FromBody] CreateCampaignRequest request,
            ClaimsPrincipal user,
            CampaignModule campaignModule,
            CancellationToken ct) =>
        {
            var hostId = EndpointHelpers.GetRequiredHostId(user);
            var created = await campaignModule.CreateCampaignAsync(hostId, request, ct);
            return Results.Created($"/api/campaigns/{created.Id}/summary", created);
        })
        .WithValidation<CreateCampaignRequest>()
        .WithSummary("建立新的限量團購與商品");

        hostCampaigns.MapGet("/{campaignId:guid}/summary", async (
            Guid campaignId,
            ClaimsPrincipal user,
            CampaignModule campaignModule,
            CancellationToken ct) =>
        {
            var hostId = EndpointHelpers.GetRequiredHostId(user);
            var summary = await campaignModule.GetCampaignSummaryAsync(hostId, campaignId, ct);
            return Results.Ok(summary);
        })
        .WithSummary("查詢團購剩餘庫存與對帳金額彙整（限本人開團）");

        hostCampaigns.MapGet("/{campaignId:guid}/orders", async (
            Guid campaignId,
            [FromQuery] string? status,
            [FromQuery] string? bankAccountLast5,
            ClaimsPrincipal user,
            ReconciliationModule reconModule,
            CancellationToken ct) =>
        {
            var hostId = EndpointHelpers.GetRequiredHostId(user);
            var orders = await reconModule.GetHostOrdersAsync(hostId, campaignId, status, bankAccountLast5, ct);
            return Results.Ok(orders);
        })
        .WithSummary("查詢團購訂單並支援依狀態與後五碼篩選（限本人開團）");

        hostCampaigns.MapPost("/{campaignId:guid}/orders/{orderId:guid}/reconcile", async (
            Guid campaignId,
            Guid orderId,
            [FromBody] ReconcileOrderRequest request,
            ClaimsPrincipal user,
            ReconciliationModule reconModule,
            CancellationToken ct) =>
        {
            var hostId = EndpointHelpers.GetRequiredHostId(user);
            var updated = await reconModule.ReconcileOrderAsync(hostId, campaignId, orderId, request, ct);
            return Results.Ok(updated);
        })
        .WithValidation<ReconcileOrderRequest>()
        .WithSummary("團主防呆核帳（Approve）或標記金額不符（FlagMismatch）");

        hostCampaigns.MapPost("/{campaignId:guid}/orders/{orderId:guid}/cancel", async (
            Guid campaignId,
            Guid orderId,
            [FromBody] CancelOrderRequest? request,
            ClaimsPrincipal user,
            ReconciliationModule reconModule,
            CancellationToken ct) =>
        {
            var hostId = EndpointHelpers.GetRequiredHostId(user);
            var updated = await reconModule.CancelOrderAsync(hostId, campaignId, orderId, request, ct);
            return Results.Ok(updated);
        })
        .WithSummary("取消未入帳訂單並原子回補商品庫存");

        // ===== 3. 買家公開下單、回報後五碼與查單 =====
        var publicGroup = app.MapGroup("/api/public").WithTags("3. Public Buyer Flow（買家下單與匯款回報）");

        publicGroup.MapGet("/campaigns/{campaignCode}", async (
            string campaignCode,
            CampaignModule campaignModule,
            CancellationToken ct) =>
        {
            var campaign = await campaignModule.GetPublicCampaignAsync(campaignCode, ct);
            return Results.Ok(campaign);
        })
        .WithSummary("依開團碼查詢公開團購商品與即時剩餘庫存");

        publicGroup.MapPost("/campaigns/{campaignCode}/orders", async (
            string campaignCode,
            [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey,
            [FromBody] PlaceOrderRequest request,
            HttpResponse httpResponse,
            OrderLedgerModule orderModule,
            CancellationToken ct) =>
        {
            var result = await orderModule.PlaceOrderAsync(campaignCode, idempotencyKey, request, ct);
            if (result.IsIdempotentReplay)
            {
                httpResponse.Headers["X-Idempotent-Replay"] = "true";
                return Results.Ok(result);
            }

            return Results.Created($"/api/public/orders/{result.OrderLookupCode}", result);
        })
        .WithValidation<PlaceOrderRequest>()
        .WithSummary("買家限量下單（需帶 Idempotency-Key，自動原子扣庫存並由伺服器重算總額）");

        publicGroup.MapPost("/orders/{orderLookupCode}/payment-report", async (
            string orderLookupCode,
            [FromBody] SubmitPaymentReportRequest request,
            ReconciliationModule reconModule,
            CancellationToken ct) =>
        {
            var result = await reconModule.SubmitPaymentReportAsync(orderLookupCode, request, ct);
            return Results.Ok(result);
        })
        .WithValidation<SubmitPaymentReportRequest>()
        .WithSummary("買家憑查單碼與手機末三碼回報轉帳後五碼與匯款金額");

        publicGroup.MapGet("/orders/{orderLookupCode}", async (
            string orderLookupCode,
            [FromQuery] string? phoneLast3,
            OrderLedgerModule orderModule,
            CancellationToken ct) =>
        {
            var result = await orderModule.LookupPublicOrderAsync(orderLookupCode, phoneLast3, ct);
            return Results.Ok(result);
        })
        .WithSummary("買家憑查單碼與手機末三碼查詢訂單與對帳進度");
    }
}
