using System.Net;
using System.Net.Http.Json;
using GroupBuyLedger.Api.Contracts;
using GroupBuyLedger.Api.Data;

namespace GroupBuyLedger.Tests;

public sealed class CoreFlowTests : IDisposable
{
    private readonly TestApiFactory _factory = new();

    public void Dispose() => _factory.Dispose();

    [Fact]
    public async Task EndToEnd_HostCreatesCampaign_BuyerOrdersAndReports_HostReconcilesSuccessfully()
    {
        using var publicClient = _factory.CreateClient();

        // 1. 團主 A 登入取得 JWT
        var hostAToken = await _factory.LoginAsHostAsync(publicClient, SeedData.HostAEmail, SeedData.HostAPassword);
        using var hostAClient = _factory.CreateAuthenticatedClient(hostAToken);

        // 2. 團主 A 建立限量團購（單價 250、限量 5 份）
        var createResp = await hostAClient.PostAsJsonAsync("/api/campaigns", new CreateCampaignRequest(
            Title: "台南手工布丁限量團",
            BankTransferHint: "展示銀行 (822) 測試帳號提示",
            ExpiresAtUtc: DateTime.UtcNow.AddDays(3),
            Items: [new CreateCampaignItemRequest("焦糖鮮奶布丁 6 入組", UnitPriceTwd: 250, InitialStock: 5)]));

        Assert.Equal(HttpStatusCode.Created, createResp.StatusCode);
        var campaign = await createResp.Content.ReadFromJsonAsync<CampaignDto>(TestApiFactory.JsonOptions);
        Assert.NotNull(campaign);
        Assert.Single(campaign.Items);
        var item = campaign.Items[0];
        Assert.Equal(5, item.RemainingStock);

        // 3. 買家查詢公開團購並下單 2 組（驗證伺服器重算 250 * 2 = 500 並扣庫存至 3）
        var orderReq = new HttpRequestMessage(HttpMethod.Post, $"/api/public/campaigns/{campaign.CampaignCode}/orders")
        {
            Content = JsonContent.Create(new PlaceOrderRequest(
                CampaignItemId: item.Id,
                Quantity: 2,
                BuyerName: "王小明",
                BuyerPhone: "0912345678"))
        };
        orderReq.Headers.Add("Idempotency-Key", "buyer-ming-order-001");

        var orderResp = await publicClient.SendAsync(orderReq);
        Assert.Equal(HttpStatusCode.Created, orderResp.StatusCode);
        var order = await orderResp.Content.ReadFromJsonAsync<OrderCreatedResponse>(TestApiFactory.JsonOptions);
        Assert.NotNull(order);
        Assert.Equal(500, order.TotalAmountTwd);
        Assert.Equal("0912-***-678", order.BuyerPhoneMasked);
        Assert.Equal("PendingPayment", order.Status);

        // 4. 買家憑查單碼與手機末 3 碼回報匯款後五碼 54321
        var reportResp = await publicClient.PostAsJsonAsync(
            $"/api/public/orders/{order.OrderLookupCode}/payment-report",
            new SubmitPaymentReportRequest("678", "54321", 500));

        Assert.Equal(HttpStatusCode.OK, reportResp.StatusCode);
        var reported = await reportResp.Content.ReadFromJsonAsync<PublicOrderLookupResponse>(TestApiFactory.JsonOptions);
        Assert.NotNull(reported);
        Assert.Equal("PaymentReported", reported.Status);
        Assert.NotNull(reported.PaymentReport);
        Assert.True(reported.PaymentReport.AmountMatches);

        // 5. 團主依後五碼 54321 篩選並核帳入帳
        var filteredOrders = await hostAClient.GetFromJsonAsync<List<HostOrderDto>>(
            $"/api/campaigns/{campaign.Id}/orders?bankAccountLast5=54321",
            TestApiFactory.JsonOptions);

        Assert.NotNull(filteredOrders);
        Assert.Single(filteredOrders);
        Assert.Equal(order.OrderId, filteredOrders[0].OrderId);

        var reconcileResp = await hostAClient.PostAsJsonAsync(
            $"/api/campaigns/{campaign.Id}/orders/{order.OrderId}/reconcile",
            new ReconcileOrderRequest(ReconciliationDecision.Approve, "網銀核對入帳 500 元無誤"));

        Assert.Equal(HttpStatusCode.OK, reconcileResp.StatusCode);
        var reconciled = await reconcileResp.Content.ReadFromJsonAsync<HostOrderDto>(TestApiFactory.JsonOptions);
        Assert.NotNull(reconciled);
        Assert.Equal("Paid", reconciled.Status);
        Assert.Single(reconciled.Audits);
        Assert.Equal("Approved", reconciled.Audits[0].Action);

        // 6. 驗證團主彙整報表：已入帳 500 元、剩餘庫存 3 組
        var summary = await hostAClient.GetFromJsonAsync<CampaignSummaryDto>(
            $"/api/campaigns/{campaign.Id}/summary",
            TestApiFactory.JsonOptions);

        Assert.NotNull(summary);
        Assert.Equal(1, summary.TotalOrders);
        Assert.Equal(1, summary.PaidCount);
        Assert.Equal(500, summary.ConfirmedPaidAmountTwd);
        Assert.Equal(0, summary.ExpectedUnpaidAmountTwd);
        Assert.Equal(3, summary.Items[0].RemainingStock);

        // 7. 買家再次查單，確認看到 Paid 狀態
        var buyerCheck = await publicClient.GetFromJsonAsync<PublicOrderLookupResponse>(
            $"/api/public/orders/{order.OrderLookupCode}?phoneLast3=678",
            TestApiFactory.JsonOptions);

        Assert.NotNull(buyerCheck);
        Assert.Equal("Paid", buyerCheck.Status);
    }
}
