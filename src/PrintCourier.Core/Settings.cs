using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace PrintCourier;

/// <summary>Protects the key of the agent in the settings file.</summary>
public interface IKeyProtector
{
    byte[] Protect(byte[] data);

    byte[] Unprotect(byte[] data);
}

/// <summary>
/// Linux and macOS: the key is not encrypted, but only the user can read the file (0600) - the same as ssh does with keys.
/// </summary>
public sealed class FilePermissions : IKeyProtector
{
    public byte[] Protect(byte[] data) => data;

    public byte[] Unprotect(byte[] data) => data;
}

/// <summary>Writes files that only the current user may read; the old content is replaced at once.</summary>
public static class PrivateFile
{
    public static void Write(string file, byte[] content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(file))!);
        var temporary = file + ".tmp";
        File.Delete(temporary);
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        using (var stream = new FileStream(temporary, options))
        {
            stream.Write(content);
        }

        File.Move(temporary, file, overwrite: true);
    }
}

/// <summary>Pairing with the server stored in settings.json.</summary>
public sealed class PairingStore(string file, IKeyProtector protector)
{
    public Pairing? Load()
    {
        try
        {
            return File.Exists(file) && JsonSerializer.Deserialize<Stored>(File.ReadAllBytes(file), Json) is { } s
                ? new Pairing(new Uri(s.Server), s.Kind, Encoding.UTF8.GetString(protector.Unprotect(Convert.FromBase64String(s.Key))), s.Name)
                : null;
        }
        catch (Exception ex) when (ex is JsonException or IOException or FormatException or CryptographicException)
        {
            return null; // damaged, or it belongs to another user: pair again
        }
    }

    public void Save(Pairing pairing) => PrivateFile.Write(file, JsonSerializer.SerializeToUtf8Bytes(
        new Stored(pairing.Server.ToString(), pairing.Kind, pairing.Name, Convert.ToBase64String(protector.Protect(Encoding.UTF8.GetBytes(pairing.Key)))), Json));

    public void Delete() => File.Delete(file);

    /// <summary>Pairing from the settings of "Expedice Tisk", as the agent was called up to version 1; null = it cannot be read.</summary>
    /// <param name="old">Protection of the key in the old file.</param>
    public static Pairing? FromExpediceTisk(string oldFile, IKeyProtector old)
    {
        try
        {
            return File.Exists(oldFile) && JsonSerializer.Deserialize<OldStored>(File.ReadAllBytes(oldFile), Json) is { } s
                ? new Pairing(new Uri(s.Server), ServerKind.Expedice, Encoding.UTF8.GetString(old.Unprotect(Convert.FromBase64String(s.KlicChraneny))), s.Firma)
                : null;
        }
        catch (Exception ex) when (ex is JsonException or IOException or FormatException or CryptographicException)
        {
            return null;
        }
    }

    private static readonly JsonSerializerOptions Json = new(MessageCodec.Json)
    {
        WriteIndented = true, Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    private sealed record OldStored(string Server, string? Firma, string KlicChraneny);

    private sealed record Stored(string Server, ServerKind Kind, string? Name, string Key);
}
