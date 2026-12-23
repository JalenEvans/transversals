using System.Text.Json;
using Transversals.GuestAgent.Semantics;

namespace Transversals.GuestAgent.Tests;

// What a password field holds never leaves the guest. The backend redacts at the source (a node read with
// IsPassword has no Value and no Text), and the session is the single place every result passes through, so it
// enforces the same rule on whatever a backend hands it. These tests use a backend that LEAKS (it returns the
// content with IsPassword set) to prove nothing downstream echoes it: snapshots, find results, live reads,
// assert and wait results, locator matching, assertion messages and ambiguous-candidate summaries.
//
// Rules pinned:
//  - Name (the field's label) and the "Value" capability are still reported; only Value and Text are removed.
//  - A locator value/text never matches a password field's content, exact or fuzzy.
//  - An assertion on value or text sees the property as absent: exists:true, equals and contains fail;
//    exists:false and notEquals pass. (No new error, and a caller cannot tell empty from filled.)
public sealed class PasswordRedactionTests
{
    private const string Secret = "s3cret-passw0rd";

    [Fact]
    public async Task T39_a_snapshot_reports_a_password_fields_label_but_not_its_content()
    {
        using JsonDocument response = await RunAsync(new LeakyBackend(Tree()), """{ "type":"snapshot" }""");

        JsonElement password = Descendant(Result(response, 0), "pw");
        Assert.Equal("Password", password.GetProperty("name").GetString());
        Assert.False(password.TryGetProperty("value", out _));
        Assert.False(password.TryGetProperty("text", out _));
        Assert.Contains("Value", password.GetProperty("capabilities").EnumerateArray().Select(item => item.GetString()));
        Assert.DoesNotContain(Secret, response.RootElement.GetRawText());
    }

    // Guard: an ordinary field in the same tree is reported as before.
    [Fact]
    public async Task T39_an_ordinary_field_next_to_a_password_field_keeps_its_value_and_text()
    {
        using JsonDocument response = await RunAsync(new LeakyBackend(Tree()), """{ "type":"snapshot" }""");

        JsonElement user = Descendant(Result(response, 0), "user");
        Assert.Equal("alice", user.GetProperty("value").GetString());
        Assert.Equal("alice text", user.GetProperty("text").GetString());
    }

    [Fact]
    public async Task T40_find_returns_the_password_field_without_its_content()
    {
        using JsonDocument response = await RunAsync(
            new LeakyBackend(Tree()),
            """{ "type":"find", "locator":{ "role":"Edit", "name":"Password" } }""");

        JsonElement node = Result(response, 0);
        Assert.Equal("Password", node.GetProperty("name").GetString());
        Assert.False(node.TryGetProperty("value", out _));
        Assert.False(node.TryGetProperty("text", out _));
        Assert.DoesNotContain(Secret, response.RootElement.GetRawText());
    }

    [Theory]
    [InlineData("""{ "value":"s3cret-passw0rd" }""")]
    [InlineData("""{ "text":"s3cret-passw0rd" }""")]
    [InlineData("""{ "role":"Edit", "value":"s3cret-passw0rd" }""")]
    [InlineData("""{ "fuzzy":true, "value":"s3cret" }""")]
    [InlineData("""{ "fuzzy":true, "text":"passw0rd" }""")]
    public async Task T41_a_locator_never_matches_a_password_fields_content(string locator)
    {
        using JsonDocument response = await RunAsync(
            new LeakyBackend(Tree()),
            $$"""{ "type":"find", "locator":{{locator}} }""");

        Assert.Equal("NOT_FOUND", Error(response).GetProperty("code").GetString());
    }

    // Guard: the same locators do find an ordinary field's content, so the cases above are about the password.
    [Theory]
    [InlineData("""{ "value":"alice" }""")]
    [InlineData("""{ "text":"alice text" }""")]
    [InlineData("""{ "fuzzy":true, "value":"alic" }""")]
    public async Task T41_a_locator_still_matches_an_ordinary_fields_content(string locator)
    {
        using JsonDocument response = await RunAsync(
            new LeakyBackend(Tree()),
            $$"""{ "type":"find", "locator":{{locator}} }""");

        Assert.Equal("user", Result(response, 0).GetProperty("id").GetString());
    }

    // Both checks: against the snapshot (locator) and against a live read (by reference).
    [Theory]
    [InlineData("Value", """{ "exists":true }""", false, false)]
    [InlineData("Value", """{ "exists":true }""", false, true)]
    [InlineData("Value", """{ "equals":"s3cret-passw0rd" }""", false, false)]
    [InlineData("Value", """{ "equals":"s3cret-passw0rd" }""", false, true)]
    [InlineData("Value", """{ "contains":"s3cret" }""", false, false)]
    [InlineData("Value", """{ "contains":"s3cret" }""", false, true)]
    [InlineData("Text", """{ "exists":true }""", false, false)]
    [InlineData("Text", """{ "equals":"s3cret-passw0rd" }""", false, true)]
    [InlineData("Text", """{ "contains":"passw0rd" }""", false, false)]
    [InlineData("Value", """{ "exists":false }""", true, false)]
    [InlineData("Value", """{ "exists":false }""", true, true)]
    [InlineData("Value", """{ "notEquals":"s3cret-passw0rd" }""", true, false)]
    [InlineData("Value", """{ "notEquals":"s3cret-passw0rd" }""", true, true)]
    [InlineData("Text", """{ "exists":false }""", true, false)]
    public async Task T42_an_assertion_on_a_password_fields_value_or_text_sees_the_property_as_absent(
        string property, string condition, bool passes, bool live)
    {
        LeakyBackend backend = new(Tree());

        using JsonDocument response = await RunAsync(backend, AssertCommands(property, condition, live));

        if (passes)
        {
            Assert.Equal("ok", response.RootElement.GetProperty("status").GetString());
        }
        else
        {
            Assert.Equal("ASSERTION_FAILED", Error(response).GetProperty("code").GetString());
        }

        if (live) Assert.True(backend.ReadCount >= 1, "The live path was not exercised.");
        Assert.DoesNotContain(Secret, response.RootElement.GetRawText());
    }

    [Fact]
    public async Task T42_the_assertion_name_of_a_password_field_still_works()
    {
        using JsonDocument response = await RunAsync(
            new LeakyBackend(Tree()),
            AssertCommands("Name", """{ "equals":"Password" }""", live: true));

        Assert.Equal("ok", response.RootElement.GetProperty("status").GetString());
        JsonElement node = Result(response, 1);
        Assert.False(node.TryGetProperty("value", out _));
        Assert.False(node.TryGetProperty("text", out _));
    }

    [Fact]
    public async Task T43_a_wait_on_a_password_field_returns_it_without_its_content()
    {
        using JsonDocument response = await RunAsync(
            new LeakyBackend(Tree()),
            """
            { "type":"wait", "locator":{ "role":"Edit", "name":"Password" },
              "assertion":{ "property":"Name", "equals":"Password" }, "timeoutMs":1000, "pollIntervalMs":100 }
            """);

        JsonElement node = Result(response, 0);
        Assert.False(node.TryGetProperty("value", out _));
        Assert.False(node.TryGetProperty("text", out _));
        Assert.DoesNotContain(Secret, response.RootElement.GetRawText());
    }

    // The candidate summaries of an ambiguous match carry each element's Text.
    [Fact]
    public async Task T44_ambiguous_candidate_summaries_do_not_carry_a_password_fields_text()
    {
        SemanticNode second = Password("pw2", "Password");
        LeakyBackend backend = new(new SemanticNode
        {
            Id = "root",
            Role = "Window",
            Children = [Password("pw1", "Password"), second],
        });

        using JsonDocument response = await RunAsync(
            backend,
            """{ "type":"find", "locator":{ "role":"Edit", "name":"Password" } }""");

        JsonElement error = Error(response);
        Assert.Equal("AMBIGUOUS_MATCH", error.GetProperty("code").GetString());
        JsonElement candidates = error.GetProperty("details").GetProperty("candidates");
        Assert.Equal(2, candidates.GetArrayLength());
        foreach (JsonElement candidate in candidates.EnumerateArray())
        {
            Assert.Equal("Password", candidate.GetProperty("name").GetString());
            Assert.False(candidate.TryGetProperty("text", out JsonElement text) && text.ValueKind != JsonValueKind.Null);
        }

        Assert.DoesNotContain(Secret, response.RootElement.GetRawText());
    }

    // A failed assertion names the property and the element, never the content it was compared with.
    [Fact]
    public async Task T44_a_failed_assertion_message_does_not_echo_a_password_fields_content()
    {
        using JsonDocument response = await RunAsync(
            new LeakyBackend(Tree()),
            AssertCommands("Value", """{ "equals":"a guess" }""", live: true));

        JsonElement error = Error(response);
        Assert.Equal("ASSERTION_FAILED", error.GetProperty("code").GetString());
        Assert.DoesNotContain(Secret, error.GetProperty("message").GetString()!);
    }

    private static SemanticNode Tree() => new()
    {
        Id = "root",
        Role = "Window",
        Children =
        [
            Password("pw", "Password"),
            new SemanticNode
            {
                Id = "user",
                Role = "Edit",
                Name = "User",
                Value = "alice",
                Text = "alice text",
                Capabilities = ["Value"],
            },
        ],
    };

    private static SemanticNode Password(string id, string name) => new()
    {
        Id = id,
        Role = "Edit",
        Name = name,
        Value = Secret,
        Text = Secret,
        Capabilities = ["Value"],
        IsPassword = true,
    };

    // A locator-based assertion checks the snapshot; "ref":"$last" after a find checks a live read.
    private static string AssertCommands(string property, string condition, bool live)
    {
        string assertion = $$"""{ "property":"{{property}}", {{condition.Trim().TrimStart('{').TrimEnd('}').Trim()}} }""";
        return live
            ? $$"""
              { "type":"find", "locator":{ "role":"Edit", "name":"Password" } },
              { "type":"assert", "ref":"$last", "assertion":{{assertion}} }
              """
            : $$"""
              { "type":"assert", "locator":{ "role":"Edit", "name":"Password" }, "assertion":{{assertion}} }
              """;
    }

    private static async Task<JsonDocument> RunAsync(LeakyBackend backend, string commands)
    {
        SemanticSession session = new(backend, new SystemSemanticClock());
        NdjsonProtocolHandler handler = new(session);
        string line = $$"""{ "id":"redact-1", "commands":[ {{commands}} ] }""";
        return JsonDocument.Parse(await handler.HandleLineAsync(line, CancellationToken.None));
    }

    private static JsonElement Result(JsonDocument response, int index)
    {
        Assert.Equal("ok", response.RootElement.GetProperty("status").GetString());
        return response.RootElement.GetProperty("results")[index];
    }

    private static JsonElement Error(JsonDocument response)
    {
        Assert.Equal("error", response.RootElement.GetProperty("status").GetString());
        return response.RootElement.GetProperty("error");
    }

    private static JsonElement Descendant(JsonElement node, string id)
    {
        if (node.GetProperty("id").GetString() == id) return node;
        if (node.TryGetProperty("children", out JsonElement children))
        {
            foreach (JsonElement child in children.EnumerateArray())
            {
                if (TryFind(child, id, out JsonElement found)) return found;
            }
        }

        throw new Xunit.Sdk.XunitException($"No node '{id}' in the snapshot.");
    }

    private static bool TryFind(JsonElement node, string id, out JsonElement found)
    {
        if (node.GetProperty("id").GetString() == id)
        {
            found = node;
            return true;
        }

        if (node.TryGetProperty("children", out JsonElement children))
        {
            foreach (JsonElement child in children.EnumerateArray())
            {
                if (TryFind(child, id, out found)) return true;
            }
        }

        found = default;
        return false;
    }

    // A backend that hands out password content together with IsPassword = true, as a provider that does
    // expose a value would be read before redaction.
    private sealed class LeakyBackend(SemanticNode root) : IRefreshableBackend
    {
        public int ReadCount { get; private set; }

        public Task<SemanticNode> SnapshotAsync(CancellationToken cancellationToken) =>
            Task.FromResult(Copy(root));

        public Task InteractAsync(string id, SemanticAction action, CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public Task<SemanticNode> ReadAsync(string backendId, CancellationToken cancellationToken)
        {
            ReadCount++;
            return Task.FromResult(Copy(Find(root, backendId)));
        }

        private static SemanticNode Find(SemanticNode node, string id) =>
            Flatten(node).First(candidate => candidate.Id == id);

        private static IEnumerable<SemanticNode> Flatten(SemanticNode node) =>
            new[] { node }.Concat(node.Children.SelectMany(Flatten));

        private static SemanticNode Copy(SemanticNode source) => new()
        {
            Id = source.Id,
            Role = source.Role,
            Name = source.Name,
            Value = source.Value,
            Text = source.Text,
            IsPassword = source.IsPassword,
            Capabilities = [.. source.Capabilities],
            Children = [.. source.Children.Select(Copy)],
        };
    }
}
