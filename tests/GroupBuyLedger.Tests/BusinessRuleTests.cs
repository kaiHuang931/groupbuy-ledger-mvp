using System.Net;
using System.Net.Http.Json;
using GroupBuyLedger.Api.Contracts;
using GroupBuyLedger.Api.Data;

namespace GroupBuyLedger.Tests;

public sealed class BusinessRuleTests : IDisposable
{
    private readonly TestApiFactory _factory = new();

    public void Dispose() => _factory.Dispose();

    [Fact]
    public async Task ConcurrentOrders_NeverOversellLimitedStock()
    {
        using var publicClient = _factory.CreateClient();
        var hostAToken = await _factory.LoginAsHostAsync(publicClient, SeedData.HostAEmail, SeedData.HostAPassword);
        using var hostAClient = _factory.CreateAuthenticatedClient(hostAToken);

        // 建立僅限量 3 份的搶購團
        var createResp = await hostAClient.PostAsJsonAsync("/api/campaigns", new CreateCampaignRequest(
            Title: "限量 3 份防超賣壓力測試團",
            BankTransferHint: "測試銀行提示",
            ExpiresAtUtc: DateTime.UtcNow.AddDays(1),
            Items: [new CreateCampaignItemRequest("限量草莓大福", 180, 3)]));

        var campaign = (await createResp.Content.ReadFromJsonAsync<CampaignDto>(TestApiFactory.JsonOptions))!;
        var itemId = campaign.Items[0].Id;

        // 模擬 10 位買家同時併發搶購（每人買 1 份）
        var tasks = Enumerable.Range(1, 10).Select(async idx =>
        {
            using var client = _factory.CreateClient();
            var req = new HttpRequestMessage(HttpMethod.Post, $"/api/public/campaigns/{campaign.CampaignCode}/orders")
            {
                Content = JsonContent.Create(new PlaceOrderRequest(
                    CampaignItemId: itemId,
                    Quantity: 1,
                    BuyerName: $"搶購買家{idx}",
                    BuyerPhone: $"09120000{idx:D2}"))
            };
            req.Headers.Add("Idempotency-Key", $"concurrent-rush-key-{idx:D2}");
            return await client.SendAsync(req);
        });

        var responses = await Task.WhenAll(tasks);

        var createdCount = responses.Count(r => r.StatusCode == HttpStatusCode.Created);
        var conflictCount = responses.Count(r => r.StatusCode == HttpStatusCode.Conflict);

        // 驗證結果：精準成交 3 筆、阻擋 7 筆，零 500 錯誤、零超賣
        Assert.Equal(3, createdCount);
        Assert.Equal(7, conflictCount);

        var summary = await hostAClient.GetFromJsonAsync<CampaignSummaryDto>(
            $"/api/campaigns/{campaign.Id}/summary",
            TestApiFactory.JsonOptions);

        Assert.NotNull(summary);
        Assert.Equal(3, summary.TotalOrders);
        Assert.Equal(0, summary.Items[0].RemainingStock);
    }

    [Fact]
    public async Task IdempotencyKey_PreventsDuplicateOrderAndRejectsPayloadMismatch()
    {
        using var client = _factory.CreateClient();
        var hostAToken = await _factory.LoginAsHostAsync(client, SeedData.HostAEmail, SeedData.HostAPassword);
        using var hostAClient = _factory.CreateAuthenticatedClient(hostAToken);

        var campaign = (await (await hostAClient.PostAsJsonAsync("/api/campaigns", new CreateCampaignRequest(
            Title: "冪等下單防呆測試團",
            BankTransferHint: "測試提示",
            ExpiresAtUtc: DateTime.UtcNow.AddDays(1),
            Items: [new CreateCampaignItemRequest("手作蛋黃酥", 420, 5)])))
            .Content.ReadFromJsonAsync<CampaignDto>(TestApiFactory.JsonOptions))!;

        var itemId = campaign.Items[0].Id;
        var payload = new PlaceOrderRequest(itemId, 2, "張重複", "0922333444");

        // 第一次送單 -> 201 Created（庫存 5 -> 3）
        var req1 = new HttpRequestMessage(HttpMethod.Post, $"/api/public/campaigns/{campaign.CampaignCode}/orders")
        {
            Content = JsonContent.Create(payload)
        };
        req1.Headers.Add("Idempotency-Key", "idem-test-0001");
        var resp1 = await client.SendAsync(req1);
        Assert.Equal(HttpStatusCode.Created, resp1.StatusCode);
        var order1 = (await resp1.Content.ReadFromJsonAsync<OrderCreatedResponse>(TestApiFactory.JsonOptions))!;
        Assert.False(order1.IsIdempotentReplay);

        // 模擬網路重試／手滑連點：同 Key 同內容 -> 200 OK 且不重複扣庫存
        var req2 = new HttpRequestMessage(HttpMethod.Post, $"/api/public/campaigns/{campaign.CampaignCode}/orders")
        {
            Content = JsonContent.Create(payload)
        };
        req2.Headers.Add("Idempotency-Key", "idem-test-0001");
        var resp2 = await client.SendAsync(req2);
        Assert.Equal(HttpStatusCode.OK, resp2.StatusCode);
        Assert.True(resp2.Headers.Contains("X-Idempotent-Replay"));
        var order2 = (await resp2.Content.ReadFromJsonAsync<OrderCreatedResponse>(TestApiFactory.JsonOptions))!;
        Assert.True(order2.IsIdempotentReplay);
        Assert.Equal(order1.OrderId, order2.OrderId);

        // 確認庫存只扣了一次（仍剩 3）
        var publicCampaign = await client.GetFromJsonAsync<CampaignDto>(
            $"/api/public/campaigns/{campaign.CampaignCode}",
            TestApiFactory.JsonOptions);
        Assert.Equal(3, publicCampaign!.Items[0].RemainingStock);

        // 同 Key 但竄改數量 -> 409 Conflict
        var req3 = new HttpRequestMessage(HttpMethod.Post, $"/api/public/campaigns/{campaign.CampaignCode}/orders")
        {
            Content = JsonContent.Create(payload with { Quantity = 3 })
        };
        req3.Headers.Add("Idempotency-Key", "idem-test-0001");
        var resp3 = await client.SendAsync(req3);
        Assert.Equal(HttpStatusCode.Conflict, resp3.StatusCode);
    }

    [Fact]
    public async Task ReconciliationStateMachine_BlocksDoubleApprovalAndGuardsAmountMismatch()
    {
        using var publicClient = _factory.CreateClient();
        var hostAToken = await _factory.LoginAsHostAsync(publicClient, SeedData.HostAEmail, SeedData.HostAPassword);
        using var hostAClient = _factory.CreateAuthenticatedClient(hostAToken);

        // 1. 針對未回報匯款的預設訂單（PendingPayment）嘗試直接核帳 -> 409 Conflict
        var prematureApprove = await hostAClient.PostAsJsonAsync(
            $"/api/campaigns/{SeedData.DemoCampaignAId}/orders/{SeedData.DemoOrderPendingId}/reconcile",
            new ReconcileOrderRequest(ReconciliationDecision.Approve, "誤按核帳"));
        Assert.Equal(HttpStatusCode.Conflict, prematureApprove.StatusCode);

        // 2. 買家回報錯誤金額（應付 190 卻只報 100）
        var wrongReport = await publicClient.PostAsJsonAsync(
            $"/api/public/orders/{SeedData.DemoOrderPendingCode}/payment-report",
            new SubmitPaymentReportRequest("321", "99887", 100));
        Assert.Equal(HttpStatusCode.OK, wrongReport.StatusCode);
        var reportedDto = (await wrongReport.Content.ReadFromJsonAsync<PublicOrderLookupResponse>(TestApiFactory.JsonOptions))!;
        Assert.False(reportedDto.PaymentReport!.AmountMatches);

        // 3. 團主未帶 AllowMismatchOverride 直接 Approve -> 應被防呆機制阻擋（409）
        var blockedApprove = await hostAClient.PostAsJsonAsync(
            $"/api/campaigns/{SeedData.DemoCampaignAId}/orders/{SeedData.DemoOrderPendingId}/reconcile",
            new ReconcileOrderRequest(ReconciliationDecision.Approve, "沒注意金額直接按核帳"));
        Assert.Equal(HttpStatusCode.Conflict, blockedApprove.StatusCode);

        // 4. 團主先標記金額不符（FlagMismatch）-> 買家補匯並重新回報正確金額 190 -> 團主核帳成功
        var flagResp = await hostAClient.PostAsJsonAsync(
            $"/api/campaigns/{SeedData.DemoCampaignAId}/orders/{SeedData.DemoOrderPendingId}/reconcile",
            new ReconcileOrderRequest(ReconciliationDecision.FlagMismatch, "少匯 90 元，已通知補款"));
        Assert.Equal(HttpStatusCode.OK, flagResp.StatusCode);

        var fixedReport = await publicClient.PostAsJsonAsync(
            $"/api/public/orders/{SeedData.DemoOrderPendingCode}/payment-report",
            new SubmitPaymentReportRequest("321", "99887", 190));
        Assert.Equal(HttpStatusCode.OK, fixedReport.StatusCode);

        var finalApprove = await hostAClient.PostAsJsonAsync(
            $"/api/campaigns/{SeedData.DemoCampaignAId}/orders/{SeedData.DemoOrderPendingId}/reconcile",
            new ReconcileOrderRequest(ReconciliationDecision.Approve, "補款完成核帳"));
        Assert.Equal(HttpStatusCode.OK, finalApprove.StatusCode);

        // 5. 對已入帳（Paid）訂單重複核帳 -> 409 Conflict（防止業績重複計算）
        var duplicateApprove = await hostAClient.PostAsJsonAsync(
            $"/api/campaigns/{SeedData.DemoCampaignAId}/orders/{SeedData.DemoOrderPendingId}/reconcile",
            new ReconcileOrderRequest(ReconciliationDecision.Approve, "不小心再按一次"));
        Assert.Equal(HttpStatusCode.Conflict, duplicateApprove.StatusCode);

        // 6. 已入帳訂單不可取消 -> 409 Conflict
        var cancelPaid = await hostAClient.PostAsJsonAsync(
            $"/api/campaigns/{SeedData.DemoCampaignAId}/orders/{SeedData.DemoOrderPendingId}/cancel",
            new CancelOrderRequest("誤刪已付款單"));
        Assert.Equal(HttpStatusCode.Conflict, cancelPaid.StatusCode);
    }

    [Fact]
    public async Task CancelUnpaidOrder_RestoresStockAtomically()
    {
        using var publicClient = _factory.CreateClient();
        var hostAToken = await _factory.LoginAsHostAsync(publicClient, SeedData.HostAEmail, SeedData.HostAPassword);
        using var hostAClient = _factory.CreateAuthenticatedClient(hostAToken);

        // 預設展示團剩餘庫存為 2，下單買 2 罐（剩餘 0）
        var req = new HttpRequestMessage(HttpMethod.Post, $"/api/public/campaigns/{SeedData.DemoCampaignACode}/orders")
        {
            Content = JsonContent.Create(new PlaceOrderRequest(SeedData.DemoItemAId, 2, "棄單測試買家", "0955111222"))
        };
        req.Headers.Add("Idempotency-Key", "cancel-restore-test-01");
        var created = (await (await publicClient.SendAsync(req))
            .Content.ReadFromJsonAsync<OrderCreatedResponse>(TestApiFactory.JsonOptions))!;

        var beforeCancel = await hostAClient.GetFromJsonAsync<CampaignSummaryDto>(
            $"/api/campaigns/{SeedData.DemoCampaignAId}/summary",
            TestApiFactory.JsonOptions);
        Assert.Equal(0, beforeCancel!.Items[0].RemainingStock);

        // 團主取消該未付款訂單 -> 庫存應回補為 2
        var cancelResp = await hostAClient.PostAsJsonAsync(
            $"/api/campaigns/{SeedData.DemoCampaignAId}/orders/{created.OrderId}/cancel",
            new CancelOrderRequest("逾期未匯款釋出名額"));
        Assert.Equal(HttpStatusCode.OK, cancelResp.StatusCode);

        var afterCancel = await hostAClient.GetFromJsonAsync<CampaignSummaryDto>(
            $"/api/campaigns/{SeedData.DemoCampaignAId}/summary",
            TestApiFactory.JsonOptions);
        Assert.Equal(2, afterCancel!.Items[0].RemainingStock);

        // 重複取消同一筆訂單 -> 409 Conflict（防止庫存被重複灌水）
        var duplicateCancel = await hostAClient.PostAsJsonAsync(
            $"/api/campaigns/{SeedData.DemoCampaignAId}/orders/{created.OrderId}/cancel",
            new CancelOrderRequest("重複取消"));
        Assert.Equal(HttpStatusCode.Conflict, duplicateCancel.StatusCode);

        var afterDuplicateCancel = await hostAClient.GetFromJsonAsync<CampaignSummaryDto>(
            $"/api/campaigns/{SeedData.DemoCampaignAId}/summary",
            TestApiFactory.JsonOptions);
        Assert.Equal(2, afterDuplicateCancel!.Items[0].RemainingStock);
    }
}
