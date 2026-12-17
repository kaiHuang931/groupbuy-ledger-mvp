using System.Net;
using System.Net.Http.Json;
using System.Text;
using GroupBuyLedger.Api.Contracts;
using GroupBuyLedger.Api.Data;

namespace GroupBuyLedger.Tests;

/// <summary>
/// 資安防護自動化驗證測試（對應交付物 C 之 4 項風險與實際測試結果）。
/// </summary>
public sealed class SecurityTests : IDisposable
{
    private readonly TestApiFactory _factory = new();

    public void Dispose() => _factory.Dispose();

    [Fact]
    public async Task Security_SqlInjectionPayloads_AreRejectedAndDatabaseRemainsIntact()
    {
        using var publicClient = _factory.CreateClient();

        // 1. 登入端點注入測試（驗證格式攔截與參數化查詢，不可繞過認證）
        var sqliLogin = await publicClient.PostAsJsonAsync("/api/auth/login", new LoginRequest(
            Email: "host-a@demo.local' OR '1'='1",
            Password: "' OR '1'='1"));
        Assert.True(sqliLogin.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized);

        // 2. 團主訂單查詢之 bankAccountLast5 參數注入測試（含 DROP TABLE payload）
        var hostAToken = await _factory.LoginAsHostAsync(publicClient, SeedData.HostAEmail, SeedData.HostAPassword);
        using var hostAClient = _factory.CreateAuthenticatedClient(hostAToken);

        var sqliFilterResp = await hostAClient.GetAsync(
            $"/api/campaigns/{SeedData.DemoCampaignAId}/orders?bankAccountLast5={Uri.EscapeDataString("12345'; DROP TABLE Orders; --")}");
        Assert.Equal(HttpStatusCode.BadRequest, sqliFilterResp.StatusCode);

        // 3. 公開團購代碼注入測試
        var sqliCampaignResp = await publicClient.GetAsync(
            $"/api/public/campaigns/{Uri.EscapeDataString("CMP-PEANUT2026' OR '1'='1")}");
        Assert.Equal(HttpStatusCode.NotFound, sqliCampaignResp.StatusCode);

        // 4. 確認 Orders 資料表完好無損，原有 2 筆種子訂單仍正常可讀
        var intactOrders = await hostAClient.GetFromJsonAsync<List<HostOrderDto>>(
            $"/api/campaigns/{SeedData.DemoCampaignAId}/orders",
            TestApiFactory.JsonOptions);
        Assert.NotNull(intactOrders);
        Assert.Equal(2, intactOrders.Count);
    }

    [Fact]
    public async Task Security_IdorCrossTenantAccess_HostBCannotReadOrModifyHostACampaignAndOrders()
    {
        using var publicClient = _factory.CreateClient();

        // 1. 未登入直接呼叫團主端點 -> 401 Unauthorized
        var unauthResp = await publicClient.GetAsync($"/api/campaigns/{SeedData.DemoCampaignAId}/orders");
        Assert.Equal(HttpStatusCode.Unauthorized, unauthResp.StatusCode);

        // 2. 以團主 B 的合法 JWT 嘗試存取／修改團主 A 的資源
        var hostBToken = await _factory.LoginAsHostAsync(publicClient, SeedData.HostBEmail, SeedData.HostBPassword);
        using var hostBClient = _factory.CreateAuthenticatedClient(hostBToken);

        var readSummary = await hostBClient.GetAsync($"/api/campaigns/{SeedData.DemoCampaignAId}/summary");
        Assert.Equal(HttpStatusCode.NotFound, readSummary.StatusCode);

        var readOrders = await hostBClient.GetAsync($"/api/campaigns/{SeedData.DemoCampaignAId}/orders");
        Assert.Equal(HttpStatusCode.NotFound, readOrders.StatusCode);

        var reconcileOther = await hostBClient.PostAsJsonAsync(
            $"/api/campaigns/{SeedData.DemoCampaignAId}/orders/{SeedData.DemoOrderReportedId}/reconcile",
            new ReconcileOrderRequest(ReconciliationDecision.Approve, "跨租戶越權測試"));
        Assert.Equal(HttpStatusCode.NotFound, reconcileOther.StatusCode);

        var cancelOther = await hostBClient.PostAsJsonAsync(
            $"/api/campaigns/{SeedData.DemoCampaignAId}/orders/{SeedData.DemoOrderPendingId}/cancel",
            new CancelOrderRequest("跨租戶越權取消測試"));
        Assert.Equal(HttpStatusCode.NotFound, cancelOther.StatusCode);

        // 3. 驗證團主 A 的訂單狀態完全沒有被竄改
        var hostAToken = await _factory.LoginAsHostAsync(publicClient, SeedData.HostAEmail, SeedData.HostAPassword);
        using var hostAClient = _factory.CreateAuthenticatedClient(hostAToken);
        var hostAOrders = await hostAClient.GetFromJsonAsync<List<HostOrderDto>>(
            $"/api/campaigns/{SeedData.DemoCampaignAId}/orders",
            TestApiFactory.JsonOptions);

        Assert.NotNull(hostAOrders);
        Assert.Equal("PaymentReported", hostAOrders.Single(o => o.OrderId == SeedData.DemoOrderReportedId).Status);
        Assert.Equal("PendingPayment", hostAOrders.Single(o => o.OrderId == SeedData.DemoOrderPendingId).Status);
    }

    [Fact]
    public async Task Security_InputValidationAndServerSidePricing_RejectsTamperingAndInvalidFormats()
    {
        using var client = _factory.CreateClient();

        // 1. 負數數量下單 -> 400 Bad Request
        var negativeQtyReq = new HttpRequestMessage(HttpMethod.Post, $"/api/public/campaigns/{SeedData.DemoCampaignACode}/orders")
        {
            Content = JsonContent.Create(new PlaceOrderRequest(SeedData.DemoItemAId, -5, "異常測試", "0912345678"))
        };
        negativeQtyReq.Headers.Add("Idempotency-Key", "sec-neg-qty-0001");
        var negativeQtyResp = await client.SendAsync(negativeQtyReq);
        Assert.Equal(HttpStatusCode.BadRequest, negativeQtyResp.StatusCode);

        // 2. 惡意在 JSON 夾帶 totalAmountTwd=1 嘗試竄改金額 -> 伺服器應忽略並依單價 190 * 1 = 190 重算
        var tamperedJson = $$"""
            {
              "campaignItemId": "{{SeedData.DemoItemAId}}",
              "quantity": 1,
              "buyerName": "竄改金額測試",
              "buyerPhone": "0933444555",
              "totalAmountTwd": 1,
              "unitPriceSnapshotTwd": 1
            }
            """;
        var tamperReq = new HttpRequestMessage(HttpMethod.Post, $"/api/public/campaigns/{SeedData.DemoCampaignACode}/orders")
        {
            Content = new StringContent(tamperedJson, Encoding.UTF8, "application/json")
        };
        tamperReq.Headers.Add("Idempotency-Key", "sec-price-tamper-01");
        var tamperResp = await client.SendAsync(tamperReq);
        Assert.Equal(HttpStatusCode.Created, tamperResp.StatusCode);
        var created = (await tamperResp.Content.ReadFromJsonAsync<OrderCreatedResponse>(TestApiFactory.JsonOptions))!;
        Assert.Equal(190, created.TotalAmountTwd);

        // 3. 非法格式後五碼（含英文字母）-> 400 Bad Request
        var badLast5Resp = await client.PostAsJsonAsync(
            $"/api/public/orders/{created.OrderLookupCode}/payment-report",
            new SubmitPaymentReportRequest("555", "abc12", 190));
        Assert.Equal(HttpStatusCode.BadRequest, badLast5Resp.StatusCode);

        // 4. 錯誤手機末三碼嘗試冒用回報匯款 -> 404 Not Found
        var wrongPhoneResp = await client.PostAsJsonAsync(
            $"/api/public/orders/{created.OrderLookupCode}/payment-report",
            new SubmitPaymentReportRequest("999", "12345", 190));
        Assert.Equal(HttpStatusCode.NotFound, wrongPhoneResp.StatusCode);
    }

    [Fact]
    public async Task Security_SensitiveDataMaskingAndSafeErrorResponses_DoNotLeakSecretsOrStackTraces()
    {
        using var publicClient = _factory.CreateClient();
        var hostAToken = await _factory.LoginAsHostAsync(publicClient, SeedData.HostAEmail, SeedData.HostAPassword);
        using var hostAClient = _factory.CreateAuthenticatedClient(hostAToken);

        // 1. 檢查 API 回應不含密碼雜湊與明文手機號碼
        var rawOrdersJson = await hostAClient.GetStringAsync($"/api/campaigns/{SeedData.DemoCampaignAId}/orders");
        Assert.DoesNotContain("PasswordHash", rawOrdersJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("0912345678", rawOrdersJson);
        Assert.Contains("0912-***-678", rawOrdersJson);

        // 2. 畸形 JSON 請求應回傳安全 ProblemDetails，不暴露 C# StackTrace 或 SQLite 內部資訊
        var malformedResp = await publicClient.PostAsync(
            "/api/auth/login",
            new StringContent("{invalid-json", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.BadRequest, malformedResp.StatusCode);
        var errorBody = await malformedResp.Content.ReadAsStringAsync();
        Assert.DoesNotContain("System.Text.Json", errorBody);
        Assert.DoesNotContain("at Microsoft.", errorBody);
        Assert.Contains("traceId", errorBody);

        // 3. 驗證安全 HTTP Header 存在
        Assert.Equal("nosniff", malformedResp.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Equal("DENY", malformedResp.Headers.GetValues("X-Frame-Options").Single());
    }
}
