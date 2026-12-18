using System.Globalization;
using System.Text.Json;
using RepoVouch.Core.Contracts;
using RepoVouch.Core.Domain;
using RepoVouch.Infrastructure;
using RepoVouch.Infrastructure.Services;

namespace RepoVouch.Api.Cli;

/// <summary>
/// Operator CLI (admin.md section 4): <c>repovouch-api token create|list|revoke</c>. Prints exactly one JSON
/// document to stdout on success (exit 0); a one-line message to stderr on failure (exit 1) or bad arguments (exit 2).
/// </summary>
public static class TokenCli
{
    private const string Usage =
        "usage: repovouch-api token create --name <name> [--scope <scope>]... [--reads-per-minute <n>] [--checks-per-day <n>] [--expires-at <timestamp>] [--note <text>]\n" +
        "       repovouch-api token list [--include-revoked]\n" +
        "       repovouch-api token revoke <tokenId>";

    private sealed class UsageException(string message) : Exception(message);

    public static async Task<int> RunAsync(string[] args, IConfiguration? configuration = null, TextWriter? stdout = null, TextWriter? stderr = null)
    {
        stdout ??= Console.Out;
        stderr ??= Console.Error;
        try
        {
            if (args.Length == 0) throw new UsageException("missing token subcommand");
            var command = args[0];
            var options = args[1..];
            if (command is not ("create" or "list" or "revoke")) throw new UsageException($"unknown token subcommand '{command}'");

            CreateTokenInput? createInput = null;
            var includeRevoked = false;
            string? revokeId = null;
            switch (command)
            {
                case "create": createInput = ParseCreate(options); break;
                case "list":
                    foreach (var o in options)
                    {
                        if (o == "--include-revoked") includeRevoked = true;
                        else throw new UsageException($"unknown option '{o}'");
                    }
                    break;
                case "revoke":
                    if (options.Length != 1 || options[0].StartsWith("--", StringComparison.Ordinal)) throw new UsageException("revoke takes exactly one tokenId");
                    revokeId = options[0];
                    break;
            }

            await using var provider = BuildServices(configuration);
            await DatabaseInitializer.InitializeAsync(provider);
            await using var scope = provider.CreateAsyncScope();
            var tokens = scope.ServiceProvider.GetRequiredService<TokenService>();

            object output;
            switch (command)
            {
                case "create":
                    output = await tokens.CreateAsync(createInput!, CancellationToken.None);
                    break;
                case "list":
                    var all = new List<TokenDto>();
                    (DateTime, string)? cursor = null;
                    while (true)
                    {
                        var (items, last, more) = await tokens.ListAsync(includeRevoked, 500, cursor, CancellationToken.None);
                        all.AddRange(items.Select(TokenService.ToDto));
                        if (!more || last is null) break;
                        cursor = (last.CreatedAt, last.Id);
                    }
                    output = all;
                    break;
                default:
                    var revoked = await tokens.RevokeAsync(revokeId!, CancellationToken.None);
                    if (revoked is null)
                    {
                        await stderr.WriteLineAsync($"error: no token with ID '{revokeId}' exists");
                        return 1;
                    }
                    output = TokenService.ToDto(revoked);
                    break;
            }

            await stdout.WriteLineAsync(JsonSerializer.Serialize(output, output.GetType(), Pretty));
            return 0;
        }
        catch (UsageException ex)
        {
            await stderr.WriteLineAsync($"error: {ex.Message}. {Usage.Split('\n')[0]}");
            return 2;
        }
        catch (ProblemException ex)
        {
            var details = ex.Errors is { Count: > 0 } errors
                ? " " + string.Join("; ", errors.Select(e => $"{e.Key}: {string.Join(" ", e.Value)}"))
                : string.Empty;
            await stderr.WriteLineAsync($"error: {ex.Detail}{details}");
            return 1;
        }
        catch (Exception ex)
        {
            await stderr.WriteLineAsync($"error: {ex.GetBaseException().Message.ReplaceLineEndings(" ")}");
            return 1;
        }
    }

    private static readonly JsonSerializerOptions Pretty = CreatePretty();

    private static JsonSerializerOptions CreatePretty()
    {
        var o = RepoVouchJson.Create();
        o.WriteIndented = true;
        return o;
    }

    private static ServiceProvider BuildServices(IConfiguration? configuration)
    {
        configuration ??= new ConfigurationBuilder()
            .AddJsonFile("appsettings.json", optional: true)
            .AddEnvironmentVariables()
            .Build();
        var services = new ServiceCollection();
        services.AddSingleton(configuration);
        services.AddLogging(); // no providers: nothing but the JSON document goes to stdout
        services.AddRepoVouchData();
        return services.BuildServiceProvider();
    }

    private static CreateTokenInput ParseCreate(string[] options)
    {
        var input = new CreateTokenInput { Scopes = [] };
        var limits = new TokenLimitsInput();
        for (var i = 0; i < options.Length; i++)
        {
            var name = options[i];
            string Value()
            {
                if (i + 1 >= options.Length) throw new UsageException($"option '{name}' needs a value");
                return options[++i];
            }

            switch (name)
            {
                case "--name": input.Name = Value(); break;
                case "--scope": input.Scopes!.Add(Value()); break;
                case "--reads-per-minute": limits.ReadsPerMinute = ParseInt(name, Value()); break;
                case "--checks-per-day": limits.ChecksPerDay = ParseInt(name, Value()); break;
                case "--note": input.Note = Value(); break;
                case "--expires-at":
                    var v = Value();
                    if (!RepoVouchJson.TryParseTimestamp(v, out var exp)) throw new UsageException($"--expires-at '{v}' is not an RFC 3339 timestamp");
                    input.ExpiresAt = exp;
                    break;
                default: throw new UsageException($"unknown option '{name}'");
            }
        }
        if (string.IsNullOrWhiteSpace(input.Name)) throw new UsageException("--name is required");
        if (input.Scopes!.Count == 0) input.Scopes = null; // server default: read, request
        if (limits.ReadsPerMinute is not null || limits.ChecksPerDay is not null) input.Limits = limits;
        return input;
    }

    private static int ParseInt(string option, string value) =>
        int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n)
            ? n
            : throw new UsageException($"{option} must be an integer");
}
