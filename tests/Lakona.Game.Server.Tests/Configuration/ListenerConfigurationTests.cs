using Lakona.Game.Server.Configuration;
using Lakona.Game.Server.Guardrails;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Lakona.Game.Server.Tests.Configuration;

public sealed class ListenerConfigurationTests
{
    [Theory]
    [InlineData("Endpoints", "{}")]
    [InlineData("Endpoints", "null")]
    [InlineData("Endpoints", "")]
    [InlineData("Endpoints", "[x")]
    [InlineData("Http:Listeners", "true")]
    [InlineData("Http:Listeners", " ")]
    public void Invalid_array_override_does_not_restore_lower_priority_children(string key, string scalar)
    {
        var path = "Lakona:" + key;
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                [path + ":0:Id"] = "test", [path + ":0:Host"] = "localhost",
                [path + ":0:Port"] = "1234", [path + ":0:Services:0"] = "payment"
            })
            .AddInMemoryCollection(new Dictionary<string, string?> { [path] = scalar }).Build();
        Assert.Contains(path, Assert.Throws<InvalidOperationException>(
            () => LakonaGameRuntimeOptions.FromConfiguration(config)).Message);
    }

    [Fact]
    public void Empty_array_override_clears_both_kinds_of_listeners()
    {
        var runtime = Bind(new()
        {
            ["Lakona:Endpoints:0:Port"] = "123", ["Lakona:Endpoints"] = "[]",
            ["Lakona:Http:Listeners:0:Port"] = "invalid", ["Lakona:Http:Listeners"] = "[]"
        });
        Assert.Empty(runtime.Endpoints);
        Assert.Empty(runtime.Http.Listeners);
    }

    [Theory]
    [InlineData("Endpoints", "[null]", ":0")]
    [InlineData("Endpoints", "[42]", ":0")]
    [InlineData("Endpoints", """[{"Transport":null}]""", ":0:Transport")]
    [InlineData("Endpoints", """[{"ConnectionLimits":null}]""", ":0:ConnectionLimits")]
    [InlineData("Endpoints", """[{"RpcServices":null}]""", ":0:RpcServices")]
    [InlineData("Endpoints", """[{"RpcServices":["login",null]}]""", ":0:RpcServices:1")]
    [InlineData("Endpoints", """[{"Port":"oops"}]""", ":0:Port")]
    [InlineData("Http:Listeners", "[null]", ":0")]
    [InlineData("Http:Listeners", """[{"Id":"x","Port":8080,"Services":null}]""", ":0:Services")]
    public void Bad_element_has_an_actionable_path(string key, string scalar, string suffix)
    {
        var path = "Lakona:" + key;
        var error = Assert.Throws<InvalidOperationException>(() => Bind(new() { [path] = scalar }));
        Assert.Contains(path + suffix, error.Message);
    }

    [Theory]
    [InlineData("Lakona:Endpoints:7", null)]
    [InlineData("Lakona:Endpoints:7", "tcp")]
    [InlineData("Lakona:Endpoints:7:ConnectionLimits", null)]
    [InlineData("Lakona:Endpoints:7:RpcServices:9", null)]
    [InlineData("Lakona:Endpoints:7:Transport", null)]
    [InlineData("Lakona:Http:Listeners:6", null)]
    public void Bad_indexed_value_has_its_original_path(string path, string? value)
    {
        var error = Assert.Throws<InvalidOperationException>(() => Bind(new() { [path] = value }));
        Assert.Contains(path, error.Message);
    }

    [Fact]
    public void Native_json_empty_arrays_clear_the_listeners()
    {
        using var stream = new MemoryStream("""{"Lakona":{"Endpoints":[],"Http":{"Listeners":[]}}}"""u8.ToArray());
        var runtime = LakonaGameRuntimeOptions.FromConfiguration(new ConfigurationBuilder().AddJsonStream(stream).Build());
        Assert.Empty(runtime.Endpoints);
        Assert.Empty(runtime.Http.Listeners);
    }

    [Fact]
    public void Native_json_preserves_empty_service_lists_but_a_blank_override_is_invalid()
    {
        using var stream = new MemoryStream("""{"Lakona":{"Endpoints":[{"RpcServices":[]}]}}"""u8.ToArray());
        var config = new ConfigurationBuilder().AddJsonStream(stream).Build();
        var runtime = LakonaGameRuntimeOptions.FromConfiguration(config);
        Assert.Empty(Assert.Single(runtime.Endpoints).RpcServices);
        var overridden = new ConfigurationBuilder().AddConfiguration(config)
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Lakona:Endpoints"] = "" }).Build();
        Assert.Throws<InvalidOperationException>(() => LakonaGameRuntimeOptions.FromConfiguration(overridden));
    }

    [Fact]
    public void Both_forms_default_http_host_to_loopback()
    {
        var indexed = Bind(new()
        {
            ["Lakona:Http:Listeners:7:Id"] = "test",
            ["Lakona:Http:Listeners:7:Port"] = "8080",
            ["Lakona:Http:Listeners:7:Services:0"] = "a"
        });
        var json = Bind(new() { ["Lakona:Http:Listeners"] = """[{"id":"test","port":8080,"services":["a"]}]""" });
        Assert.Equal("127.0.0.1", Assert.Single(indexed.Http.Listeners).Host);
        Assert.Equal("127.0.0.1", Assert.Single(json.Http.Listeners).Host);
    }

    [Fact]
    public void Validation_reports_the_original_service_and_transport_keys()
    {
        var runtime = Bind(new()
        {
            ["Lakona:Endpoints:7:Transport"] = "fault",
            ["Lakona:Endpoints:7:RpcServices:3"] = "chat",
            ["Lakona:Endpoints:7:RpcServices:9"] = "CHAT"
        });
        var diagnostics = new LakonaGameRuntimeValidator().Validate(runtime).Diagnostics;
        Assert.Contains(diagnostics, d => d.Code == "LAKONA10027" && d.Message.Contains("Lakona:Endpoints:7:RpcServices:9"));
        Assert.Contains(diagnostics, d => d.Code == "LAKONA10020" && d.Message.Contains("Lakona:Endpoints:7:Transport"));
    }

    private static LakonaGameRuntimeOptions Bind(Dictionary<string, string?> values) =>
        LakonaGameRuntimeOptions.FromConfiguration(new ConfigurationBuilder().AddInMemoryCollection(values).Build());
}
