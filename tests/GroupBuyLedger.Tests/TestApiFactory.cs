using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using GroupBuyLedger.Api.Contracts;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;

namespace GroupBuyLedger.Tests;

/// <summary>
/// 每個測試類別使用獨立的暫存 SQLite 資料庫檔案，確保測試完全隔離、可重現且不污染開發資料庫。
/// </summary>
public sealed class TestApiFactory : WebApplicationFactory<Program>
{
    private readonly string _dbPath = Path.Combine(
        Path.GetTempPath(),
        $"groupbuy-ledger-test-{Guid.NewGuid():N}.db");

    public static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        // 使用 UseSetting 確保設定在 Program.cs 讀取 builder.Configuration 之前即已生效
        builder.UseSetting("DB_CONNECTION_STRING", $"Data Source={_dbPath}");
        builder.UseSetting("JWT_SIGNING_KEY", "TestOnlySigningKey_NotForProduction_1234567890!");
        builder.UseSetting("SEED_DEMO_DATA", "true");
    }

    public async Task<string> LoginAsHostAsync(HttpClient client, string email, string password)
    {
        var resp = await client.PostAsJsonAsync("/api/auth/login", new LoginRequest(email, password));
        resp.EnsureSuccessStatusCode();
        var payload = await resp.Content.ReadFromJsonAsync<LoginResponse>(JsonOptions);
        return payload!.AccessToken;
    }

    public HttpClient CreateAuthenticatedClient(string token)
    {
        var client = CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        TryDeleteFile(_dbPath);
        TryDeleteFile(_dbPath + "-wal");
        TryDeleteFile(_dbPath + "-shm");
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // 暫存檔若尚被釋放中則忽略
        }
    }
}
