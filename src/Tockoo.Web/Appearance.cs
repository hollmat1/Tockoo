using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;

namespace Tockoo.Web;

/// <summary>What tells installations apart: a name such as PROD and a colour. Visible before signing in, so never put anything private in it.</summary>
public sealed partial record Appearance(string? Environment, string? Theme)
{
    /// <summary>The colours themselves are in app.css. "default" is the plain look.</summary>
    public static readonly IReadOnlyList<string> Themes = ["default", "blue", "green", "teal", "orange", "red", "purple", "black"];

    [GeneratedRegex(@"^[\w .-]{1,30}$")]
    private static partial Regex NamePattern();

    /// <summary>Unusable values are left out and reported. A typing mistake in a colour must not keep the scheduler from starting.</summary>
    public static Appearance Read(IConfiguration config, Action<string>? problem = null)
    {
        var (name, theme) = (config["Ui:Environment"]?.Trim(), config["Ui:Theme"]?.Trim().ToLowerInvariant());
        if (!string.IsNullOrEmpty(name) && !NamePattern().IsMatch(name)) { problem?.Invoke("Ui:Environment is ignored: use up to 30 letters, digits, spaces, '.', '_' or '-'."); name = null; }
        if (!string.IsNullOrEmpty(theme) && !Themes.Contains(theme)) { problem?.Invoke($"Ui:Theme is ignored: use one of {string.Join(", ", Themes)}."); theme = null; }
        return new(string.IsNullOrEmpty(name) ? null : name, string.IsNullOrEmpty(theme) || theme == "default" ? null : theme);
    }

    /// <summary>Runs in the page's head, so the page never shows in the wrong colour first.</summary>
    internal string Script() => $$"""
        window.tockoo = {{JsonSerializer.Serialize(this, JsonSerializerOptions.Web)}};
        if (tockoo.theme) document.documentElement.dataset.theme = tockoo.theme;
        if (tockoo.environment) document.title = tockoo.environment + ' \u00b7 Tockoo';
        """;
}
