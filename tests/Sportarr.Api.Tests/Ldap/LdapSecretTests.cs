using System.Net;
using System.Text.Json.Nodes;
using FluentAssertions;
using Sportarr.Api.Services;
using Sportarr.Api.Services.Ldap;

namespace Sportarr.Api.Tests.Ldap;

/// <summary>
/// Logs travel in support bundles and issue reports. The bind password and
/// the password of a test sign-in must not reach either of them.
/// </summary>
public class LdapSecretTests
{
    private const string BindSecret = "rare-bind-xkw-992";
    private const string TypedPassword = "rare-typed-qqz-441";
    private const string BindDn = "cn=search,dc=example,dc=com";

    private static Task<HttpResponseMessage> TestAsync(LdapTestServer server, JsonObject block) =>
        server.PostAsync("/api/settings/ldap/test", new JsonObject
        {
            ["ldap"] = block.DeepClone(),
            ["username"] = "jane",
            ["password"] = TypedPassword,
        });

    private static async Task<string> BodyOfAsync(HttpResponseMessage response) =>
        await response.Content.ReadAsStringAsync();

    private static async Task<string> ErrorOfAsync(HttpResponseMessage response)
    {
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, await response.Content.ReadAsStringAsync());
        return JsonNode.Parse(await response.Content.ReadAsStringAsync())!["error"]!.GetValue<string>();
    }

    [Fact]
    public async Task No_log_line_and_no_answer_holds_the_bind_password_or_the_typed_password()
    {
        await using var server = await LdapTestServer.StartAsync(config =>
        {
            config.LdapBindDn = BindDn;
            config.LdapBindPassword = BindSecret;
        });
        // The page sends the mask it read, so the test runs with the stored password.
        var block = server.LdapBlock();
        block["bindDn"] = BindDn;
        block["bindPassword"] = "••••••••";

        // A test sign-in that passes.
        using (var passed = await TestAsync(server, block))
        {
            passed.StatusCode.Should().Be(HttpStatusCode.OK);
            (await BodyOfAsync(passed)).Should().NotContain(BindSecret).And.NotContain(TypedPassword);
        }

        // A test sign-in that the directory refuses.
        server.Directory.Bind = (_, _, _, _) => Task.FromResult(false);
        using (var refused = await TestAsync(server, block))
        {
            (await ErrorOfAsync(refused)).Should().Be("The directory refused this username and password.");
        }

        // A test sign-in where the directory throws.
        server.Directory.Find = (_, _, _) => throw new LdapDirectoryException(LdapDirectoryException.Other,
            "The directory did not answer the search.");
        using (var failed = await TestAsync(server, block))
        {
            (await ErrorOfAsync(failed)).Should().Be("The directory did not answer the search.");
        }

        var lines = server.Logs.ToList();
        lines.Should().NotBeEmpty();
        lines.Should().NotContain(line => line.Contains(BindSecret, StringComparison.Ordinal));
        lines.Should().NotContain(line => line.Contains(TypedPassword, StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_save_with_a_new_bind_password_masks_it_in_the_answer_and_keeps_it_out_of_the_log()
    {
        const string newBind = "rare-new-bind-vmr-558";
        await using var server = await LdapTestServer.StartAsync();
        var block = server.LdapBlock(("id-jane", "jane"));
        block["bindDn"] = BindDn;
        block["bindPassword"] = newBind;
        var testId = await server.RunTestAsync(block);

        using var saved = await server.SaveAsync(security =>
        {
            security["authenticationMethod"] = "ldap";
            var copy = block.DeepClone().AsObject();
            copy["testId"] = testId;
            security["ldap"] = copy;
        });
        var answer = await BodyOfAsync(saved);

        saved.StatusCode.Should().Be(HttpStatusCode.OK, answer);
        answer.Should().NotContain(newBind, "the answer is the request body, and the bind password in it is masked");
        // The mask goes back, written by the serializer as escaped Unicode.
        var echoed = JsonNode.Parse(JsonNode.Parse(answer)!["securitySettings"]!.GetValue<string>())!;
        echoed["ldap"]!["bindPassword"]!.GetValue<string>().Should().Be("••••••••");
        (await server.ConfigAsync()).LdapBindPassword.Should().Be(newBind);

        var lines = server.Logs.ToList();
        lines.Should().NotContain(line => line.Contains(newBind, StringComparison.Ordinal));
        lines.Should().NotContain(line => line.Contains(TypedPassword, StringComparison.Ordinal));
    }

    // ---- The rules of the log formatter, as a second guard ----

    public static TheoryData<string, string[]> CredentialValues() => new()
    {
        { "{\"bindPassword\":\"alpha beta\"}", ["alpha", "beta"] },
        { "{\"bindPassword\":\"alpha,beta\"}", ["alpha", "beta"] },
        { "{\"bindPassword\":\"alpha \\\"beta\\\" gamma\"}", ["alpha", "beta", "gamma"] },
        // The escape and the space together are one case. The generic
        // password pattern matches the Password inside bindPassword and
        // would consume the escape before the whole-value pattern sees it.
        { "{\"bindPassword\":\"alpha \\\"beta gamma\"}", ["alpha", "beta", "gamma"] },
        { "{\"bind_password\":\"alpha \\\"beta gamma\"}", ["alpha", "beta", "gamma"] },
        { "{\"clientSecret\":\"alpha beta\"}", ["alpha", "beta"] },
        { "bindPassword=alpha%20beta", ["alpha%20beta"] },
    };

    [Theory]
    [MemberData(nameof(CredentialValues))]
    public void The_log_formatter_masks_a_credential_value_whole(string line, string[] parts)
    {
        // A bind password can hold a space, a comma or an escaped quote.
        // The masked line must hold none of the value.
        var masked = LogSanitizer.Sanitize(line);

        masked.Should().Contain("REDACTED");
        foreach (var part in parts)
        {
            masked.Should().NotContain(part);
        }
    }
}