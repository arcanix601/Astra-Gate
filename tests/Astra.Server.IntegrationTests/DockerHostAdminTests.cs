using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Astra.Server.Hosting;
using Astra.Server.Security;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace Astra.Server.IntegrationTests;

/// <summary>
/// <c>ASTRA_ALLOW_HOST_ADMIN=true</c> unlocks local-only admin features (Skills, resource library, built-in tools,
/// local/client MCP, backups) for a signed-in Docker host browser without relaxing session login or opening Cloudflare
/// Tunnel remote visitors (issue #72).
/// </summary>
public class DockerHostAdminTests
{
    private const string PeerHeader = "X-Test-Peer";

    [Fact]
    public async Task Host_Admin_Flag_Unlocks_Skills_Library_Tools_And_Mcp_For_Signed_In_Docker_Host_Only()
    {
        await using var host = await TestHost.StartAsync(b => b.Services.AddSingleton<IStartupFilter, PeerFromHeader>());
        var options = host.App.Services.GetRequiredService<ServerOptions>();
        options.Host = "0.0.0.0";
        options.AdminPasswordHash = PasswordHasher.Hash("correct-horse");

        string? cookie = null;
        async Task<(HttpStatusCode Status, JsonNode? Body)> Send(HttpMethod method, string path, object? body = null, bool withCookie = true, bool cloudflare = false)
        {
            using var req = new HttpRequestMessage(method, path);
            req.Headers.Host = "localhost:17321";
            // Docker bridge gateway peer IP (non-loopback, as seen inside a container).
            req.Headers.Add(PeerHeader, "172.17.0.1");
            req.Headers.Add("X-Astra-Admin", "1");
            if (cloudflare) req.Headers.Add("Cf-Ray", "abc123-LAX");
            if (withCookie && cookie is not null) req.Headers.Add("Cookie", cookie);
            if (body is not null) req.Content = JsonContent.Create(body, options: TestHost.JsonOptions);
            using var res = await host.Client.SendAsync(req);
            if (res.Headers.TryGetValues("Set-Cookie", out var set)) cookie = set.Single().Split(';')[0];
            var text = await res.Content.ReadAsStringAsync();
            return (res.StatusCode, string.IsNullOrEmpty(text) ? null : JsonNode.Parse(text));
        }

        // 1. Default (AllowHostAdmin = false): signed-in Docker host is blocked from local-only features.
        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Post, "/api/auth/login", new { password = "correct-horse" })).Status);
        var authBefore = (await Send(HttpMethod.Get, "/api/auth/status")).Body!;
        Assert.True(authBefore["required"]!.GetValue<bool>());
        Assert.False(authBefore["hostAdmin"]!.GetValue<bool>());
        Assert.False((await Send(HttpMethod.Get, "/api/library/skills")).Body!["canCreate"]!.GetValue<bool>());
        Assert.False((await Send(HttpMethod.Get, "/api/library/instructions")).Body!["canWrite"]!.GetValue<bool>());
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(HttpMethod.Post, "/api/library/instructions", new { name = "demo", body = "hi", targets = Array.Empty<object>() })).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(HttpMethod.Put, "/api/tools/settings", new { fetch = new { allowPrivate = true } })).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(HttpMethod.Post, "/api/mcp/servers", new { name = "M", url = "https://mcp.example.com/mcp" })).Status);

        // 2. Opt in (ASTRA_ALLOW_HOST_ADMIN=true): session auth is STILL required!
        options.AllowHostAdmin = true;
        Assert.Equal(HttpStatusCode.Unauthorized, (await Send(HttpMethod.Get, "/api/library/skills", withCookie: false)).Status);

        // 3. Signed-in Docker host browser can now use Skills, resource library, tools and MCP.
        var authAfter = (await Send(HttpMethod.Get, "/api/auth/status")).Body!;
        Assert.True(authAfter["required"]!.GetValue<bool>());
        Assert.True(authAfter["hostAdmin"]!.GetValue<bool>());
        Assert.True((await Send(HttpMethod.Get, "/api/library/skills")).Body!["canCreate"]!.GetValue<bool>());
        Assert.True((await Send(HttpMethod.Get, "/api/library/instructions")).Body!["canWrite"]!.GetValue<bool>());
        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Post, "/api/library/instructions", new { name = "docker-note", body = "hi", targets = Array.Empty<object>() })).Status);
        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Put, "/api/tools/settings", new { fetch = new { allowPrivate = true } })).Status);
        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Post, "/api/mcp/servers", new { name = "M", url = "https://mcp.example.com/mcp" })).Status);

        // 4. Cloudflare Tunnel visitors are NEVER granted host admin even when AllowHostAdmin = true.
        var cfAuth = (await Send(HttpMethod.Get, "/api/auth/status", cloudflare: true)).Body!;
        Assert.True(cfAuth["remote"]!.GetValue<bool>());
        Assert.False(cfAuth["hostAdmin"]!.GetValue<bool>());
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(HttpMethod.Put, "/api/tools/settings", new { fetch = new { allowPrivate = false } }, cloudflare: true)).Status);
    }

    private sealed class PeerFromHeader : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((ctx, forward) =>
            {
                if (ctx.Request.Headers.TryGetValue(PeerHeader, out var ip) && IPAddress.TryParse(ip.ToString(), out var parsed))
                    ctx.Connection.RemoteIpAddress = parsed;
                return forward();
            });
            next(app);
        };
    }
}
