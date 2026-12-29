using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace LocalToolkit.Licensing;

// One receipt per local launcher profile. Never key it by character, account or machine.
internal sealed class LicenseAcceptance
{
    private const string Scope = "LocalToolkit,Dredgen,Wayfinder";
    private readonly string path;
    private readonly string version;
    public string Digest { get; }

    public LicenseAcceptance(string directory, string terms)
    {
        path = Path.Combine(directory, "acceptance.json");
        var normalized = terms.ReplaceLineEndings("\n");
        var titleEnd = normalized.IndexOf('\n');
        if (titleEnd <= 0 || string.IsNullOrWhiteSpace(normalized[(titleEnd + 1)..]))
            throw new InvalidDataException("许可正文缺失。");
        version = normalized[..titleEnd];
        Digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)));
    }

    public bool IsAccepted
    {
        get
        {
            try
            {
                if (!File.Exists(path)) return false;
                using var stream = File.OpenRead(path);
                if (stream.Length > 4096) return false;
                // Avoid caching plugin types in process-wide JSON metadata during hot reload.
                using var doc = JsonDocument.Parse(stream);
                var value = doc.RootElement;
                return value.ValueKind == JsonValueKind.Object
                    && value.TryGetProperty("Format", out var format) && format.ValueKind == JsonValueKind.Number
                    && format.TryGetInt32(out var n) && n == 1
                    && TextEquals(value, "Scope", Scope) && TextEquals(value, "Decision", "accepted")
                    && TextEquals(value, "LicenseVersion", version) && TextEquals(value, "LicenseSha256", Digest)
                    && value.TryGetProperty("AcceptedUtc", out var time) && time.ValueKind == JsonValueKind.String
                    && time.TryGetDateTimeOffset(out var utc) && utc > DateTimeOffset.UnixEpoch && utc.Offset == TimeSpan.Zero;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                return false;
            }
        }
    }

    private static bool TextEquals(JsonElement record, string name, string expected)
        => record.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.String
            && field.ValueEquals(expected);

    public bool TryAccept(bool confirmed)
    {
        if (!confirmed) return false;
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var json = new Utf8JsonWriter(file))
            {
                json.WriteStartObject();
                json.WriteNumber("Format", 1);
                json.WriteString("Scope", Scope);
                json.WriteString("LicenseVersion", version);
                json.WriteString("LicenseSha256", Digest);
                json.WriteString("Decision", "accepted");
                json.WriteString("AcceptedUtc", DateTimeOffset.UtcNow);
                json.WriteEndObject();
            }
            File.Move(temp, path, overwrite: true);
            return IsAccepted;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
        finally
        {
            try { File.Delete(temp); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }
}

// Dalamud loads plugins in independent contexts. Share only strings, never plugin objects,
// UI delegates or assembly types that could keep an unloaded plugin alive.
internal sealed class LicensePrompt
{
    private const string Hidden = "hidden", Saved = "saved";
    private readonly string key;
    private readonly string owner = Guid.NewGuid().ToString("N");

    public LicensePrompt(string directory, string digest)
    {
        var profile = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(directory.ToUpperInvariant())));
        key = string.Intern($"LocalToolkit.License.{profile}.{digest}");
    }

    private string? State
    {
        get => AppDomain.CurrentDomain.GetData(key) as string;
        set => AppDomain.CurrentDomain.SetData(key, value);
    }

    public bool Visible
    {
        get
        {
            lock (key)
            {
                State ??= owner;
                return State == owner;
            }
        }
    }

    public bool CheckReceipt => State == Saved;
    public void Join() { lock (key) { if (State is null or Saved) State = owner; } }
    public void Reopen() { lock (key) { if (State is null or Hidden) State = owner; } }
    public void Defer() { lock (key) { if (State == owner) State = Hidden; } }
    public void NotifySaved() { lock (key) { if (State == owner) State = Saved; } }
    public void Retry() { lock (key) { if (State == Saved) State = owner; } }
    public void Leave() { lock (key) { if (State == owner) State = null; } }
}
