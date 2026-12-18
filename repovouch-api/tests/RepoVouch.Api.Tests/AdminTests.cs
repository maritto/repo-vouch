using System.Net;
using Microsoft.Extensions.Configuration;
using RepoVouch.Api.Cli;
using static RepoVouch.Api.Tests.Http;

namespace RepoVouch.Api.Tests;

public class AdminTests
{
    [Fact]
    public async Task Token_lifecycle()
    {
        using var app = new ApiFactory();
        var admin = await app.CreateTokenAsync(["admin"], name: "ops");
        var client = app.Client(admin);

        var created = await client.PostAsync("/api/v1/admin/tokens", Body(new { name = "laptop-claude", limits = new { checksPerDay = 7 }, note = (string?)null }));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var j = await created.JsonAsync();
        var id = (string)j["token"]!["id"]!;
        var secret = (string)j["secret"]!;
        Assert.Matches("^rvk_[A-Za-z0-9_-]{43}$", secret);
        Assert.Equal(secret[..12], (string?)j["token"]!["prefix"]);
        Assert.Equal($"/api/v1/admin/tokens/{id}", created.Headers.Location?.OriginalString);
        Assert.Equal(["read", "request"], j["token"]!["scopes"]!.AsArray().Select(x => (string)x!).ToArray());
        Assert.Equal(120, (int?)j["token"]!["limits"]!["readsPerMinute"]);
        Assert.Equal(7, (int?)j["token"]!["limits"]!["checksPerDay"]);
        Assert.Null(j["token"]!["lastUsedAt"]);
        Assert.Equal("no-store", created.Header("Cache-Control"));

        var one = await (await client.GetAsync($"/api/v1/admin/tokens/{id}")).JsonAsync();
        Assert.Equal("laptop-claude", (string?)one["name"]);
        Assert.Null(one["secret"]);

        var list = await (await client.GetAsync("/api/v1/admin/tokens?limit=1")).JsonAsync();
        Assert.Single(list["items"]!.AsArray());
        Assert.Equal(id, (string?)list["items"]![0]!["id"]); // newest first
        var page2 = await (await client.GetAsync($"/api/v1/admin/tokens?limit=1&cursor={(string)list["nextCursor"]!}")).JsonAsync();
        Assert.Equal("ops", (string?)page2["items"]![0]!["name"]);
        Assert.Null(page2["nextCursor"]);

        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"/api/v1/admin/tokens/{id}")).StatusCode);
        var revoked = await (await client.GetAsync($"/api/v1/admin/tokens/{id}")).JsonAsync();
        var revokedAt = (string?)revoked["revokedAt"];
        Assert.NotNull(revokedAt);
        app.Clock.Advance(TimeSpan.FromMinutes(5));
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"/api/v1/admin/tokens/{id}")).StatusCode); // idempotent
        Assert.Equal(revokedAt, (string?)(await (await client.GetAsync($"/api/v1/admin/tokens/{id}")).JsonAsync())["revokedAt"]);

        var active = await (await client.GetAsync("/api/v1/admin/tokens")).JsonAsync();
        Assert.Single(active["items"]!.AsArray());
        var all = await (await client.GetAsync("/api/v1/admin/tokens?includeRevoked=true")).JsonAsync();
        Assert.Equal(2, all["items"]!.AsArray().Count);

        await AssertProblemAsync(await client.GetAsync("/api/v1/admin/tokens/tok_01JEX9R7A2M5KD8ZQ3VW6TNHB4"), 404, "not_found");
        await AssertProblemAsync(await client.DeleteAsync("/api/v1/admin/tokens/tok_01JEX9R7A2M5KD8ZQ3VW6TNHB4"), 404, "not_found");
    }

    [Fact]
    public async Task Self_revocation_is_a_conflict()
    {
        using var app = new ApiFactory();
        var admin = await app.CreateTokenAsync(["admin"]);
        var me = (string)(await (await app.Client(admin).GetAsync("/api/v1/token")).JsonAsync())["token"]!["id"]!;
        await AssertProblemAsync(await app.Client(admin).DeleteAsync($"/api/v1/admin/tokens/{me}"), 409, "conflict");
    }

    [Fact]
    public async Task Create_validation_errors()
    {
        using var app = new ApiFactory();
        var r = await app.Client(await app.CreateTokenAsync(["admin"])).PostAsync("/api/v1/admin/tokens",
            Body(new { scopes = new[] { "write" }, limits = new { readsPerMinute = 0 }, expiresAt = "2020-01-01T00:00:00Z" }));
        await AssertProblemAsync(r, 400, "invalid_request");
        var errors = (await r.JsonAsync())["errors"]!;
        Assert.Equal("The name field is required.", (string?)errors["name"]![0]);
        Assert.Equal("Unknown scope 'write'.", (string?)errors["scopes"]![0]);
        Assert.NotNull(errors["limits.readsPerMinute"]);
        Assert.NotNull(errors["expiresAt"]);
    }

    [Fact]
    public async Task Queue_view_and_cancel()
    {
        using var app = new ApiFactory();
        var admin = await app.CreateTokenAsync(["admin"], name: "ops");
        var user = await app.CreateTokenAsync(name: "laptop-claude");
        var a = (string)(await (await app.Client(user).PostAsync("/api/v1/check-requests", Body(new { repository = "acme/one" }))).JsonAsync())["request"]!["id"]!;
        app.Clock.Advance(TimeSpan.FromSeconds(1));
        var b = (string)(await (await app.Client().PostAsync("/api/v1/check-requests", Body(new { repository = "acme/two", @ref = "dev" }))).JsonAsync())["request"]!["id"]!;

        var q = await (await app.Client(admin).GetAsync("/api/v1/admin/queue")).JsonAsync();
        Assert.Equal(2, (int?)q["counts"]!["queued"]);
        Assert.Equal(0, (int?)q["counts"]!["running"]);
        Assert.Equal(a, (string?)q["items"]![0]!["id"]);
        Assert.Equal("token", (string?)q["items"]![0]!["requestedBy"]!["kind"]);
        Assert.Equal("laptop-claude", (string?)q["items"]![0]!["requestedBy"]!["tokenName"]);
        Assert.Equal("anonymous", (string?)q["items"]![1]!["requestedBy"]!["kind"]);
        Assert.Null(q["items"]![1]!["requestedBy"]!["tokenId"]);
        Assert.Equal(0, (int?)q["items"]![1]!["attempts"]);
        Assert.False((bool)q["items"]![1]!["forced"]!);
        Assert.Equal(2, (int?)q["items"]![1]!["queuePosition"]);

        var cancel = await app.Client(admin).PostAsync($"/api/v1/admin/check-requests/{b}/cancel", null);
        Assert.Equal(HttpStatusCode.OK, cancel.StatusCode);
        var c = await cancel.JsonAsync();
        Assert.Equal("failed", (string?)c["status"]);
        Assert.Equal("cancelled", (string?)c["failure"]!["code"]);
        Assert.Equal("Cancelled by an operator.", (string?)c["failure"]!["message"]);
        Assert.True((bool)c["failure"]!["retryable"]!);
        Assert.Null(c["pollAfterSeconds"]);
        Assert.NotNull(c["finishedAt"]);

        await AssertProblemAsync(await app.Client(admin).PostAsync($"/api/v1/admin/check-requests/{b}/cancel", null), 409, "conflict");
        await AssertProblemAsync(await app.Client(admin).PostAsync("/api/v1/admin/check-requests/req_01JF2Z8K4QW3N7T5XH9RBCDVEM/cancel", null), 404, "not_found");

        var failed = await (await app.Client(admin).GetAsync("/api/v1/admin/queue?status=failed")).JsonAsync();
        Assert.Equal(b, (string?)Assert.Single(failed["items"]!.AsArray())!["id"]);
        await AssertProblemAsync(await app.Client(admin).GetAsync("/api/v1/admin/queue?status=done"), 400, "invalid_request");

        // A failed request is never reused: a new submission creates a new request.
        var again = await app.Client().PostAsync("/api/v1/check-requests", Body(new { repository = "acme/two", @ref = "dev" }));
        Assert.Equal(HttpStatusCode.Accepted, again.StatusCode);
    }

    [Fact]
    public async Task Admin_endpoints_send_no_cors_headers()
    {
        using var app = new ApiFactory(new() { ["REPOVOUCH_CORS_ALLOWED_ORIGINS"] = "*" });
        var client = app.Client(await app.CreateTokenAsync(["admin"]));
        client.DefaultRequestHeaders.Add("Origin", "https://evil.example");
        var r = await client.GetAsync("/api/v1/admin/tokens");
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        Assert.Equal("", r.Header("Access-Control-Allow-Origin"));
    }

    [Fact]
    public async Task Bootstrap_admin_token()
    {
        var secret = "rvk_" + new string('Q', 20) + "bootstrapSecretValue123";
        using var app = new ApiFactory(new() { ["REPOVOUCH_BOOTSTRAP_ADMIN_TOKEN"] = secret });
        var r = await app.Client(secret).GetAsync("/api/v1/admin/tokens");
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        var item = (await r.JsonAsync())["items"]![0]!;
        Assert.Equal("bootstrap", (string?)item["name"]);
        Assert.Equal("Created from REPOVOUCH_BOOTSTRAP_ADMIN_TOKEN", (string?)item["note"]);
        Assert.Equal(["admin"], item["scopes"]!.AsArray().Select(x => (string)x!).ToArray());
    }
}

public class CliTests
{
    [Fact]
    public async Task Create_list_revoke()
    {
        var db = Path.Combine(Path.GetTempPath(), "repovouch-tests", $"cli-{Guid.NewGuid():N}.db");
        Directory.CreateDirectory(Path.GetDirectoryName(db)!);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["REPOVOUCH_DB_CONNECTION"] = $"Data Source={db}",
        }).Build();

        async Task<(int Code, string Out, string Err)> Run(params string[] args)
        {
            var o = new StringWriter();
            var e = new StringWriter();
            var code = await TokenCli.RunAsync(args, config, o, e);
            return (code, o.ToString(), e.ToString());
        }

        var create = await Run("create", "--name", "ops-admin", "--scope", "admin", "--checks-per-day", "9", "--note", "first");
        Assert.Equal(0, create.Code);
        var created = System.Text.Json.Nodes.JsonNode.Parse(create.Out)!;
        Assert.Matches("^rvk_[A-Za-z0-9_-]{43}$", (string)created["secret"]!);
        Assert.Equal("admin", (string?)created["token"]!["scopes"]![0]);
        Assert.Equal(9, (int?)created["token"]!["limits"]!["checksPerDay"]);
        var id = (string)created["token"]!["id"]!;

        var list = await Run("list");
        Assert.Equal(0, list.Code);
        Assert.Single(System.Text.Json.Nodes.JsonNode.Parse(list.Out)!.AsArray());

        var revoke = await Run("revoke", id);
        Assert.Equal(0, revoke.Code);
        Assert.NotNull(System.Text.Json.Nodes.JsonNode.Parse(revoke.Out)!["revokedAt"]);
        Assert.Empty(System.Text.Json.Nodes.JsonNode.Parse((await Run("list")).Out)!.AsArray());
        Assert.Single(System.Text.Json.Nodes.JsonNode.Parse((await Run("list", "--include-revoked")).Out)!.AsArray());

        var bad = await Run("create");
        Assert.Equal(2, bad.Code);
        Assert.Equal("", bad.Out);
        Assert.Contains("--name is required", bad.Err);

        var invalid = await Run("create", "--name", "x", "--scope", "write");
        Assert.Equal(1, invalid.Code);
        Assert.Contains("Unknown scope", invalid.Err);

        Assert.Equal(1, (await Run("revoke", "tok_01JEX9R7A2M5KD8ZQ3VW6TNHB4")).Code);
        Assert.Equal(2, (await Run("frobnicate")).Code);

        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { File.Delete(db); } catch (IOException) { }
    }
}
