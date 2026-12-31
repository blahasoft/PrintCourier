using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace PrintCourier;

/// <param name="Page">Page of the release for people.</param>
/// <param name="File">Address of the file for this system; null = the release does not have one.</param>
/// <param name="Sha256">Hash of the file as GitHub reports it.</param>
public sealed record Update(Version Version, Uri Page, Uri? File, string? Sha256);

/// <summary>New versions from GitHub Releases. Nothing about the computer or the user is sent.</summary>
public sealed class Updates(HttpClient http, Uri? api = null)
{
    public const string Repository = "blahasoft/PrintCourier";

    private readonly Uri api = api ?? new Uri($"https://api.github.com/repos/{Repository}/releases/latest");

    /// <summary>The latest release if it is newer than the running version, otherwise null.</summary>
    /// <param name="fileName">Name of the file for this system, e.g. PrintCourier.exe.</param>
    public async Task<Update?> FindAsync(string currentVersion, string fileName, CancellationToken cancel)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, api);
        request.Headers.UserAgent.ParseAdd("PrintCourier"); // GitHub refuses requests without it
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        using var answer = await http.SendAsync(request, cancel);
        if (answer.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return null; // no release yet
        }

        answer.EnsureSuccessStatusCode();
        var release = await answer.Content.ReadFromJsonAsync<Release>(MessageCodec.Json, cancel) ?? throw new JsonException("empty answer");
        if (!Version.TryParse(release.Tag.TrimStart('v'), out var version) || !Version.TryParse(currentVersion, out var current) || version <= current)
        {
            return null;
        }

        if (release.Page is not { IsAbsoluteUri: true, Scheme: "https", Host: "github.com" })
        {
            throw new JsonException("the page of the release is not on GitHub"); // the agent opens it for the user
        }

        var asset = release.Assets.FirstOrDefault(a => a.Name == fileName);
        return new Update(version, release.Page, asset?.Address,
            asset?.Digest is { } digest && digest.StartsWith("sha256:", StringComparison.Ordinal) ? digest["sha256:".Length..] : null);
    }

    /// <summary>
    /// Is the downloaded program really the offered version? The publisher signs other programs as well, and older versions with
    /// known mistakes stay signed for ever.
    /// </summary>
    public static bool IsOffered(string? product, string? productVersion, Update update) =>
        product == AgentApp.Name && Version.TryParse(productVersion, out var version) && version == update.Version;

    /// <summary>Downloads the file and checks its hash; a file that does not match is deleted.</summary>
    public async Task DownloadAsync(Update update, string target, CancellationToken cancel)
    {
        if (update.File is null || update.Sha256 is null)
        {
            throw new InvalidDataException(Lang.T("The release has no file with a hash for this system.", "Vydání nemá soubor s otiskem pro tento systém."));
        }

        try
        {
            using (var answer = await http.GetAsync(update.File, HttpCompletionOption.ResponseHeadersRead, cancel))
            {
                answer.EnsureSuccessStatusCode();
                await using var file = File.Create(target);
                await answer.Content.CopyToAsync(file, cancel);
            }

            await using var check = File.OpenRead(target);
            if (!string.Equals(Convert.ToHexString(await SHA256.HashDataAsync(check, cancel)), update.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException(Lang.T("The downloaded update does not match its hash.", "Stažená aktualizace neodpovídá svému otisku."));
            }
        }
        catch
        {
            File.Delete(target);
            throw;
        }
    }

    /// <summary>Set PRINTCOURIER_NO_UPDATES to anything to turn the check off.</summary>
    public const string OffVariable = "PRINTCOURIER_NO_UPDATES";

    /// <summary>Looks for a new version a minute after the start and then once a day.</summary>
    /// <param name="found">Returns false when the same version should be reported again the next day (the download failed).</param>
    public static async Task WatchAsync(string currentVersion, string fileName, LogWriter log, Func<Updates, Update, CancellationToken, Task<bool>> found,
        CancellationToken cancel)
    {
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable(OffVariable)))
        {
            return;
        }

        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        var updates = new Updates(http);
        var reported = currentVersion;
        try
        {
            for (var wait = TimeSpan.FromMinutes(1); ; wait = TimeSpan.FromDays(1))
            {
                await Task.Delay(wait, cancel);
                try
                {
                    if (await updates.FindAsync(reported, fileName, cancel) is { } update)
                    {
                        log(Lang.T($"New version {update.Version} is available.", $"Je k dispozici nová verze {update.Version}."));
                        reported = await found(updates, update, cancel) ? update.Version.ToString() : reported;
                    }
                }
                catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException && !cancel.IsCancellationRequested)
                {
                    log(Lang.T($"The check for a new version failed: {ex.Message}", $"Novou verzi se nepovedlo zjistit: {ex.Message}"));
                }
            }
        }
        catch (OperationCanceledException)
        {
            // the agent is stopping
        }
    }

    private sealed record Release([property: JsonPropertyName("tag_name")] string Tag, [property: JsonPropertyName("html_url")] Uri Page,
        [property: JsonPropertyName("assets")] IReadOnlyList<Asset> Assets);

    private sealed record Asset([property: JsonPropertyName("name")] string Name, [property: JsonPropertyName("browser_download_url")] Uri Address,
        [property: JsonPropertyName("digest")] string? Digest = null);
}
