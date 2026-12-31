using System.Collections.Concurrent;
using System.Text.Json;

namespace PrintCourier;

public interface ISiteApproval
{
    /// <summary>May the site (e.g. https://shop.example) print on this computer?</summary>
    Task<bool> IsAllowedAsync(string site, CancellationToken cancel);
}

/// <summary>
/// Sites that may or may not print through the local interface, stored in a JSON file. The user decides about an unknown site;
/// the question is asked once even if the page connects several times. No answer = not this time, ask again later.
/// </summary>
/// <param name="ask">true = allow, false = deny, null = no answer.</param>
public sealed class ApprovedSites(string file, Func<string, CancellationToken, Task<bool?>> ask) : ISiteApproval
{
    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    private readonly Lock gate = new();
    private readonly ConcurrentDictionary<string, Lazy<Task<bool>>> questions = new(StringComparer.OrdinalIgnoreCase);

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

    public Task<bool> IsAllowedAsync(string site, CancellationToken cancel) => Decisions.TryGetValue(site, out var allowed)
        ? Task.FromResult(allowed)
        : questions.GetOrAdd(site, s => new Lazy<Task<bool>>(() => AskAsync(s, cancel))).Value;

    public void Decide(string site, bool allowed) => Change(all => all[site] = allowed);

    /// <summary>Forgets all decisions and returns how many there were.</summary>
    public int Forget()
    {
        var count = Decisions.Count;
        Change(all => all.Clear());
        return count;
    }

    /// <summary>Origin of a site as browsers send it (https://shop.example); null = not a web address.</summary>
    public static string? Normalize(string? address) =>
        Uri.TryCreate(address, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" ? uri.GetLeftPart(UriPartial.Authority) : null;

    private async Task<bool> AskAsync(string site, CancellationToken cancel)
    {
        try
        {
            var answer = await ask(site, cancel);
            if (answer is { } allowed)
            {
                Decide(site, allowed);
            }

            return answer == true;
        }
        finally
        {
            questions.TryRemove(site, out _);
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
