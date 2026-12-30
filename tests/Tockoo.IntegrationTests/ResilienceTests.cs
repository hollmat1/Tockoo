using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Xunit;

namespace Tockoo.IntegrationTests;

public class ResilienceTests
{
    [ClusterFact]
    public async Task Database_outage_during_a_job_loses_nothing_and_repeats_nothing()
    {
        await using var c = new Cluster();
        await c.StartAsync("A", "Web,Orchestrator,Agent");
        var run = await c.PublishAndRunAsync("outage",
            new { id = "slow", node = "A", executable = c.Script("slow", 5) },
            new { id = "next", node = "A", executable = c.Script("next"), dependsOn = new[] { new { jobId = "slow" } } });
        await c.Until("slow has started", () => Task.FromResult(c.Starts().Length == 1));
        await c.SetDatabaseAsync(online: false);
        try
        {
            await c.Until("slow has finished without a database", () => Task.FromResult(c.Trace().Contains("slow done")));
            Assert.Equal(HttpStatusCode.ServiceUnavailable, (await c.Http.GetAsync("/health/ready")).StatusCode);
            await Task.Delay(8000);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, (await c.Http.GetAsync("/api/nodes")).StatusCode);
        }
        finally { await c.SetDatabaseAsync(online: true); }
        // The dashboard is back at once, not after the driver has stopped repeating an old error.
        await c.Until("the dashboard works again", async () => (await c.Http.GetAsync("/api/nodes")).IsSuccessStatusCode, 8);
        await c.WaitRunAsync(run, "Succeeded", 90);
        Assert.Equal(["slow A 1", "next A 1"], c.Starts());
        var logs = (await c.GetAsync($"/api/runs/{run}/jobs/slow/logs?attempt=1&stream=stdout")).ToJsonString();
        Assert.Contains("hello", logs);
    }

    [ClusterFact]
    public async Task Dashboard_sign_in_works_over_https_and_plain_http_is_refused()
    {
        await using var c = new Cluster();
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        var pfx = Path.Combine(c.Dir, "tls.pfx");
        File.WriteAllBytes(pfx, cert.Export(X509ContentType.Pfx, "test"));
        var tls = Cluster.FreePort();
        c.Extra["Auth__AllowInsecureHttp"] = "false";
        c.Extra["Kestrel__Endpoints__Http__Url"] = $"http://127.0.0.1:{c.Port}";
        c.Extra["Kestrel__Endpoints__Https__Url"] = $"https://127.0.0.1:{tls}";
        c.Extra["Kestrel__Endpoints__Https__Certificate__Path"] = pfx;
        c.Extra["Kestrel__Endpoints__Https__Certificate__Password"] = "test";
        await c.StartAsync("A", "Web,Orchestrator");

        Assert.Equal(HttpStatusCode.MisdirectedRequest, (await c.Http.GetAsync("/api/dags")).StatusCode);

        var cookies = new CookieContainer();
        using var handler = new HttpClientHandler { CookieContainer = cookies, ServerCertificateCustomValidationCallback = (_, x, _, _) => x?.Thumbprint == cert.Thumbprint };
        using var browser = new HttpClient(handler) { BaseAddress = new($"https://127.0.0.1:{tls}") };
        Assert.Equal(HttpStatusCode.Unauthorized, (await browser.GetAsync("/api/session")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await browser.PostAsJsonAsync("/api/session", new { apiKey = "wrong" })).StatusCode);
        (await browser.PostAsJsonAsync("/api/session", new { apiKey = "operator" })).EnsureSuccessStatusCode();
        var cookie = Assert.Single(cookies.GetAllCookies());
        Assert.True(cookie is { Secure: true, HttpOnly: true });
        var session = await browser.GetFromJsonAsync<System.Text.Json.Nodes.JsonNode>("/api/session");
        Assert.True((bool)session!["operator"]!);
        Assert.False((bool)session["admin"]!);

        // The session survives a restart, because its keys are stored with the service.
        c.Crash("A");
        await c.StartAsync("A", "Web,Orchestrator");
        Assert.Equal(HttpStatusCode.OK, (await browser.GetAsync("/api/session")).StatusCode);
        await browser.DeleteAsync("/api/session");
        Assert.Equal(HttpStatusCode.Unauthorized, (await browser.GetAsync("/api/session")).StatusCode);
    }
}
