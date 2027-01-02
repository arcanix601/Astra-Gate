using System.Net;
using System.Text.Json.Nodes;
using Astra.Core;
using Astra.Core.Clients;
using Astra.Core.Models;
using Astra.Core.Tokens;
using Astra.Gateway.Pipeline;
using Microsoft.Extensions.DependencyInjection;

namespace Astra.Server.IntegrationTests;

/// <summary>
/// Per-account RPM limits through the gateway and admin API: OAuth subscriptions (Copilot, Claude, Codex, …) default
/// to 50 RPM per account while plugin and API-key pool accounts default to unlimited (0). Multi-account modes spill over
/// to accounts with headroom; saturation returns 429 with Retry-After and fails over to the next provider in a pool.
/// </summary>
public class AccountRpmLimitTests
{
    private const string ChatOk =
        """{"id":"chatcmpl-1","object":"chat.completion","model":"gpt-5.6-sol","choices":[{"index":0,"message":{"role":"assistant","content":"ok"},"finish_reason":"stop"}],"usage":{"prompt_tokens":5,"completion_tokens":2,"total_tokens":7}}""";

    private const string ChatBody = """{"model":"gpt-5.6-sol","messages":[{"role":"user","content":"hi"}]}""";

    private static async Task<GatewayFixture> StartCopilotAsync(
        string[] accountIds, string? switchMode = null, int? providerRpm = null)
    {
        var gw = await GatewayFixture.StartAsync(
            ClientKinds.Codex, ApiProtocol.OpenAIChat, _ => FakeUpstream.Json(ChatOk),
            authScheme: AuthSchemes.OAuthSubscription);
        gw.Provider.TemplateId = "github-copilot-subscription";
        var sub = new JsonObject();
        if (switchMode is not null) sub["switch_mode"] = switchMode;
        if (providerRpm is { } rpm) sub[SubscriptionSupport.AccountRpmLimitKey] = rpm;
        if (sub.Count > 0) gw.Provider.Settings["subscription"] = sub;
        await gw.Host.Db.Providers.UpdateAsync(gw.Provider);

        var protector = gw.Host.App.Services.GetRequiredService<ISecretProtector>();
        for (var i = 0; i < accountIds.Length; i++)
        {
            var id = accountIds[i];
            await gw.Host.Db.Accounts.InsertAsync(new ProviderAccount
            {
                Id = id,
                ProviderId = gw.Provider.Id,
                DisplayName = id,
                AccessTokenEnc = protector.Protect("tok-" + id),
                RefreshTokenEnc = protector.Protect("rt-" + id),
                ExpiresAtUtc = DateTimeOffset.UtcNow + TimeSpan.FromHours(1),
                Status = AccountStatus.Active,
                IsCurrent = i == 0,
                SortOrder = i,
            });
        }
        return gw;
    }

    private static List<FakeUpstream.Seen> ChatRequests(GatewayFixture gw) =>
        gw.Upstream.Requests.Where(r => r.Url.AbsolutePath.EndsWith("/chat/completions", StringComparison.Ordinal)).ToList();

    private static string[] Tokens(GatewayFixture gw) =>
        ChatRequests(gw).Select(r => r.Headers["authorization"].Replace("Bearer ", "")).ToArray();

    [Fact]
    public async Task Copilot_Subscription_Defaults_To_50_Rpm_Per_Account_And_Returns_429_With_RetryAfter()
    {
        await using var gw = await StartCopilotAsync(["acc-1"]);

        var (policyStatus, policy) = await gw.Host.SendAsync(HttpMethod.Get, $"/api/providers/{gw.Provider.Id}/subscription-policy");
        Assert.Equal(HttpStatusCode.OK, policyStatus);
        Assert.Equal(ProviderAccount.DefaultSubscriptionRpm, policy!["accountRpmLimit"]!.GetValue<int>());

        for (var i = 0; i < 50; i++)
        {
            var ok = await gw.PostAsync("/v1/chat/completions", ChatBody);
            Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        }

        var blocked = await gw.PostAsync("/v1/chat/completions", ChatBody);
        Assert.Equal(HttpStatusCode.TooManyRequests, blocked.StatusCode);
        Assert.True(blocked.Headers.TryGetValues("Retry-After", out var retryValues));
        Assert.True(int.Parse(retryValues.Single()) >= 1);
        Assert.Equal(50, ChatRequests(gw).Count);
    }

    [Fact]
    public async Task Failover_And_Balanced_Modes_Spill_Over_To_Next_Account_Before_429()
    {
        await using var gw = await StartCopilotAsync(["acc-a", "acc-b"], switchMode: SwitchModes.Failover, providerRpm: 2);

        for (var i = 0; i < 4; i++)
        {
            var ok = await gw.PostAsync("/v1/chat/completions", ChatBody);
            Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        }
        Assert.Equal(["tok-acc-a", "tok-acc-a", "tok-acc-b", "tok-acc-b"], Tokens(gw));

        var fifth = await gw.PostAsync("/v1/chat/completions", ChatBody);
        Assert.Equal(HttpStatusCode.TooManyRequests, fifth.StatusCode);
        Assert.Equal(4, ChatRequests(gw).Count);

        // Balanced mode with sticky session also spills over when the bound account hits its cap.
        await using var gwBal = await StartCopilotAsync(["bal-a", "bal-b"], switchMode: SwitchModes.Balanced, providerRpm: 2);
        var headers = new (string, string)[] { ("x-session-id", "sess-1") };
        for (var i = 0; i < 4; i++)
        {
            var ok = await gwBal.PostAsync("/v1/chat/completions", ChatBody, null, headers);
            Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        }
        Assert.Equal(["tok-bal-a", "tok-bal-a", "tok-bal-b", "tok-bal-b"], Tokens(gwBal));
        var balFifth = await gwBal.PostAsync("/v1/chat/completions", ChatBody, null, headers);
        Assert.Equal(HttpStatusCode.TooManyRequests, balFifth.StatusCode);
    }

    [Fact]
    public async Task Admin_Api_Configures_Provider_Default_And_Account_Override_And_Clears_Override()
    {
        await using var gw = await StartCopilotAsync(["acc-a"], switchMode: SwitchModes.Manual, providerRpm: 1);

        // Validation rejects negative or over-max RPM limits.
        var (badPolicy, _) = await gw.Host.SendAsync(HttpMethod.Put, $"/api/providers/{gw.Provider.Id}/subscription-policy", new { accountRpmLimit = -1 });
        Assert.Equal(HttpStatusCode.BadRequest, badPolicy);
        var (badAccount, _) = await gw.Host.SendAsync(HttpMethod.Patch, "/api/provider-accounts/acc-a", new { rpmLimit = ProviderAccount.MaxRpmLimit + 1 });
        Assert.Equal(HttpStatusCode.BadRequest, badAccount);

        // Per-account override: 0 makes acc-a unlimited despite provider default 1.
        var (patchStatus, list) = await gw.Host.SendAsync(HttpMethod.Patch, "/api/provider-accounts/acc-a", new { rpmLimit = 0 });
        Assert.Equal(HttpStatusCode.OK, patchStatus);
        Assert.Equal(0, list!.AsArray()[0]!["rpmLimit"]!.GetValue<int>());

        for (var i = 0; i < 3; i++)
            Assert.Equal(HttpStatusCode.OK, (await gw.PostAsync("/v1/chat/completions", ChatBody)).StatusCode);

        // Clear override -> falls back to provider default (1 RPM).
        var (clearStatus, cleared) = await gw.Host.SendAsync(HttpMethod.Patch, "/api/provider-accounts/acc-a", new { clearRpmLimit = true });
        Assert.Equal(HttpStatusCode.OK, clearStatus);
        Assert.Null(cleared!.AsArray()[0]!["rpmLimit"]);

        Assert.Equal(HttpStatusCode.OK, (await gw.PostAsync("/v1/chat/completions", ChatBody)).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await gw.PostAsync("/v1/chat/completions", ChatBody)).StatusCode);

        // Provider policy set to 0 disables RPM limiting for inheriting accounts.
        var (putStatus, updatedPolicy) = await gw.Host.SendAsync(HttpMethod.Put, $"/api/providers/{gw.Provider.Id}/subscription-policy", new { accountRpmLimit = 0 });
        Assert.Equal(HttpStatusCode.OK, putStatus);
        Assert.Equal(0, updatedPolicy!["accountRpmLimit"]!.GetValue<int>());
        Assert.Equal(HttpStatusCode.OK, (await gw.PostAsync("/v1/chat/completions", ChatBody)).StatusCode);
    }

    [Fact]
    public async Task Key_Pool_Defaults_To_Unlimited_And_Enforces_Explicit_Rpm()
    {
        await using var gw = await GatewayFixture.StartAsync(ClientKinds.Codex, ApiProtocol.OpenAIChat, _ => FakeUpstream.Json(ChatOk));
        // Adding a second key moves the provider to key_pool mode.
        var (addStatus, _) = await gw.Host.SendAsync(HttpMethod.Post, $"/api/providers/{gw.Provider.Id}/keys", new { key = "sk-second", rpmLimit = 1 });
        Assert.Equal(HttpStatusCode.OK, addStatus);

        var (policyStatus, policy) = await gw.Host.SendAsync(HttpMethod.Get, $"/api/providers/{gw.Provider.Id}/subscription-policy");
        Assert.Equal(HttpStatusCode.OK, policyStatus);
        Assert.Equal(0, policy!["accountRpmLimit"]!.GetValue<int>());

        // Set provider-level RPM = 1 on the key pool; both keys now cap at 1 RPM each (2 total before 429).
        await gw.Host.SendAsync(HttpMethod.Put, $"/api/providers/{gw.Provider.Id}/subscription-policy", new { accountRpmLimit = 1 });
        Assert.Equal(HttpStatusCode.OK, (await gw.PostAsync("/v1/chat/completions", ChatBody)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await gw.PostAsync("/v1/chat/completions", ChatBody)).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await gw.PostAsync("/v1/chat/completions", ChatBody)).StatusCode);
    }

    [Fact]
    public async Task Saturated_Account_Provider_Fails_Over_To_Next_Provider_In_Pool()
    {
        await using var gw = await StartCopilotAsync(["acc-1"], switchMode: SwitchModes.Manual, providerRpm: 1);
        await gw.Host.Db.Providers.InsertModelAsync(new ProviderModel { ProviderId = gw.Provider.Id, ModelId = "gpt-5.6-sol", Enabled = true });
        var protector = gw.Host.App.Services.GetRequiredService<ISecretProtector>();
        var backup = new Provider
        {
            Id = "prov-backup",
            Name = "Backup API",
            AuthScheme = AuthSchemes.Bearer,
            ApiKeyEnc = protector.Protect("sk-backup"),
            Endpoints = [new ProviderEndpoint { Protocol = ApiProtocol.OpenAIChat, BaseUrl = "https://backup.test/v1" }],
            PreferredUpstreamProtocols = [ApiProtocol.OpenAIChat],
            Enabled = true,
        };
        await gw.Host.Db.Providers.InsertWithModelsAsync(backup, [new ProviderModel { ProviderId = backup.Id, ModelId = "gpt-5.6-sol", Enabled = true }]);

        // Bare token with a provider pool: Copilot (1 RPM) first, Backup API second.
        var token = (await gw.Host.Db.Tokens.ListAsync()).Single();
        token.PoolJson = Json.Serialize(new TokenPool
        {
            Strategy = TokenPoolStrategies.Failover,
            Sticky = TokenPoolSticky.Off,
            Failover = true,
            Members =
            [
                new TokenPoolMember { ProviderId = gw.Provider.Id },
                new TokenPoolMember { ProviderId = backup.Id },
            ],
        });
        await gw.Host.Db.Tokens.UpdateAsync(token);

        var first = await gw.PostAsync("/v1/chat/completions", ChatBody, gw.Token);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(["tok-acc-1"], Tokens(gw));

        // Copilot's only account is now at 1/1 RPM: the second request automatically routes to Backup API.
        var second = await gw.PostAsync("/v1/chat/completions", ChatBody, gw.Token);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.Equal(["tok-acc-1", "sk-backup"], Tokens(gw));
    }
}
