using System.Text.Json;

namespace PrintCourier;

public interface ISiteApproval
{
    /// <summary>May the site (e.g. https://shop.example) print on this computer?</summary>
    Task<bool> IsAllowedAsync(string site, CancellationToken cancel);

    /// <summary>Does the permission still hold? For a site that is already connected; the user may have taken it back.</summary>
    bool IsAllowedNow(string site);
}

/// <summary>
/// Sites that may or may not print through the local interface, stored in a JSON file. The user decides about an unknown site;
/// the question is asked once even if the page connects several times. No answer = not this time, ask again later.
/// <para>Any page on the internet can cause a question, so they are limited: one at a time, a site without an answer waits for
/// <see cref="Pause"/>, and after <see cref="MaxRefused"/> refused questions in <see cref="Period"/> nobody is asked about.</para>
/// </summary>
/// <param name="ask">true = allow, false = deny, null = no answer.</param>
public sealed class ApprovedSites(string file, Func<string, CancellationToken, Task<bool?>> ask, TimeProvider? time = null) : ISiteApproval
{
    public static readonly TimeSpan Pause = TimeSpan.FromMinutes(1);

    public static readonly TimeSpan Period = TimeSpan.FromMinutes(10);

    public const int MaxRefused = 5;

    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    private readonly Lock gate = new();
    private readonly TimeProvider time = time ?? TimeProvider.System;
    private readonly List<(string Site, DateTimeOffset When)> refused = [];
    private (string Site, Task<bool> Answer)? question;

    /// <summary>Stored decisions (site → allowed). Always read from the file: the command line may have changed it.</summary>
    public IReadOnlyDictionary<string, bool> Decisions
    {
        get
        {
            lock (gate)
            {
                return Load();
            }
        }
    }

    public Task<bool> IsAllowedAsync(string site, CancellationToken cancel)
    {
        lock (gate)
        {
            if (Load().TryGetValue(site, out var allowed))
            {
                return Task.FromResult(allowed);
            }

            if (question is { } open)
            {
                return open.Site == site ? open.Answer : Task.FromResult(false);
            }

            var now = time.GetUtcNow();
            refused.RemoveAll(r => now - r.When >= Period);
            if (refused.Count >= MaxRefused || refused.Any(r => r.Site == site && now - r.When < Pause))
            {
                return Task.FromResult(false);
            }

            var answer = AskAsync(site, cancel);
            question = (site, answer);
            return answer;
        }
    }

    public bool IsAllowedNow(string site) => Decisions.TryGetValue(site, out var allowed) && allowed;

    public void Decide(string site, bool allowed) => Change(all => all[site] = allowed);

    /// <summary>Forgets all decisions and returns how many there were.</summary>
    public int Forget()
    {
        var count = Decisions.Count;
        Change(all => all.Clear());
        return count;
    }

    /// <summary>Origin of a site as browsers send it (https://shop.example); null = not a web address.</summary>
    public static string? Normalize(string? address) => Uri.TryCreate(address, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https"
        ? $"{uri.Scheme}://{(uri.HostNameType == UriHostNameType.IPv6 ? uri.Host : uri.IdnHost)}{(uri.IsDefaultPort ? "" : $":{uri.Port}")}"
        : null;

    /// <summary>What the user should know before allowing the site, or null.</summary>
    public static string? Warning(string site) => new Uri(site) is { Scheme: "http", IsLoopback: false }
        ? Lang.T("The site is not encrypted (http): anybody on the way to it can pretend to be this site and print as well.",
            "Web není šifrovaný (http): kdokoli po cestě k němu se za něj může vydávat a tisknout také.")
        : null;

    private async Task<bool> AskAsync(string site, CancellationToken cancel)
    {
        await Task.Yield(); // the caller first notes that the question is open
        bool? answer = null;
        try
        {
            answer = await ask(site, cancel);
            if (answer is { } allowed)
            {
                Decide(site, allowed);
            }

            return answer == true;
        }
        finally
        {
            lock (gate)
            {
                question = null;
                if (answer != true)
                {
                    refused.Add((site, time.GetUtcNow()));
                }
            }
        }
    }

    private void Change(Action<Dictionary<string, bool>> change)
    {
        lock (gate)
        {
            var all = Load();
            change(all);
            PrivateFile.Write(file, JsonSerializer.SerializeToUtf8Bytes(all, Indented));
        }
    }

    private Dictionary<string, bool> Load()
    {
        try
        {
            if (File.Exists(file))
            {
                return new(JsonSerializer.Deserialize<Dictionary<string, bool>>(File.ReadAllBytes(file)) ?? [], StringComparer.OrdinalIgnoreCase);
            }
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            // a damaged file = nothing is decided, the user will be asked again
        }

        return new(StringComparer.OrdinalIgnoreCase);
    }
}
