using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using LocalToolkit.Licensing;

if (args.Length is not (0 or 3))
{
    Console.Error.WriteLine("Usage: LicenseAcceptance [LocalToolkit.dll Dredgen.dll Wayfinder.dll]");
    return 2;
}

var checks = 0;
void Check(bool ok, string description)
{
    if (!ok) throw new InvalidOperationException("FAIL " + description);
    ++checks;
}

static string ReadText(Stream source)
{
    using var reader = new StreamReader(source, new UTF8Encoding(false, true));
    return reader.ReadToEnd().ReplaceLineEndings("\n");
}

// Read the PE resource table directly. No plugin code, Dalamud, or game installation is loaded.
static (string AssemblyName, string License) ReadLicense(string dll)
{
    using var file = File.OpenRead(dll);
    using var pe = new PEReader(file);
    var metadata = pe.GetMetadataReader();
    var name = metadata.GetString(metadata.GetAssemblyDefinition().Name);
    var entry = metadata.ManifestResources.Select(metadata.GetManifestResource)
        .Single(r => metadata.GetString(r.Name) == "LocalToolkit.License");
    if (!entry.Implementation.IsNil) throw new InvalidDataException("License must be embedded in " + name);
    var directory = pe.PEHeaders.CorHeader!.ResourcesDirectory;
    var offset = checked((int)entry.Offset);
    var data = pe.GetSectionData(directory.RelativeVirtualAddress).GetReader(offset, checked(directory.Size - offset));
    var length = data.ReadInt32();
    if (length <= 0 || length > data.RemainingBytes) throw new InvalidDataException("Invalid resource in " + name);
    using var stream = new MemoryStream(data.ReadBytes(length));
    return (name, ReadText(stream));
}

// A process-wide serializer cache can hold a plugin's types after Dalamud unloads it.
// Keep all strong references in this frame so only the tested code can retain the context.
[MethodImpl(MethodImplOptions.NoInlining)]
static WeakReference ExerciseReload(string directory, string terms)
{
    var context = new AssemblyLoadContext("license-regression", isCollectible: true);
    var weak = new WeakReference(context);
    try
    {
        var assembly = context.LoadFromAssemblyPath(typeof(LicenseAcceptance).Assembly.Location);
        var type = assembly.GetType(typeof(LicenseAcceptance).FullName!, true)!;
        var instance = Activator.CreateInstance(type, directory, terms);
        if (type.GetMethod("TryAccept")!.Invoke(instance, [true]) is not true ||
            type.GetProperty("IsAccepted")!.GetValue(instance) is not true)
            throw new InvalidOperationException("FAIL isolated receipt round trip");
    }
    finally { context.Unload(); }
    return weak;
}

var terms = ReadText(Assembly.GetExecutingAssembly().GetManifestResourceStream("Tests.License")!);
var version = terms.Split('\n')[0];
var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(terms)));
Check(version.Length != 0 && terms.Contains('\n'), "source LICENSE must include a title and body");
var root = Directory.CreateTempSubdirectory("license-check-");
try
{
    var loaded = ExerciseReload(Path.Combine(root.FullName, "reload"), terms);
    for (var i = 0; i < 10 && loaded.IsAlive; ++i)
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
    }
    Check(!loaded.IsAlive, "reading and writing a receipt permits complete unloading");
    var directory = Path.Combine(root.FullName, "private-test-profile");
    var marker = Path.Combine(directory, "acceptance.json");
    LicenseAcceptance Open() => new(directory, terms);
    var first = Open();
    var a = new LicensePrompt(directory, digest);
    var b = new LicensePrompt(directory, digest);
    var c = new LicensePrompt(directory, digest);
    a.Join();
    b.Join();
    c.Join();
    Check(a.Visible && !b.Visible && !c.Visible, "one prompt for three independent entries");
    b.NotifySaved();
    Check(!a.CheckReceipt, "an inactive prompt cannot signal acceptance");
    a.Defer();
    Check(!a.Visible && !b.Visible && !c.Visible && !c.CheckReceipt, "closing defers all three");
    b.Reopen();
    Check(b.Visible && !a.Visible && !c.Visible, "a command on a second plugin can reopen");
    b.Leave();
    Check(c.Visible && !a.Visible, "unloading the current owner hands off");
    c.NotifySaved();
    Check(!c.Visible && a.CheckReceipt && c.CheckReceipt && !first.IsAccepted,
        "a signal alone never creates a valid receipt");
    var other = new LicensePrompt(Path.Combine(directory, "separate"), digest);
    other.Join();
    Check(other.Visible && !other.CheckReceipt, "independent launcher profiles");
    var updated = new LicensePrompt(directory, new string('B', 64));
    updated.Join();
    Check(updated.Visible && !updated.CheckReceipt, "different license texts are independent");
    a.Retry();
    Check(a.Visible && !c.CheckReceipt, "failed read reopens without automatic acceptance");
    a.Leave();
    c.Leave();
    updated.Leave();
    other.Leave();
    Check(first.Digest == digest, "SHA256 of UTF-8 license with LF endings");
    Check(!first.IsAccepted && !Open().IsAccepted, "no implicit acceptance on first load");
    Check(!first.TryAccept(false) && !first.IsAccepted, "unchecked confirmation cannot accept");
    Check(!File.Exists(marker), "opening or declining writes no acceptance marker");
    Directory.CreateDirectory(directory);
    Check(!Open().IsAccepted, "empty existing directory also requires consent");

    var before = DateTimeOffset.UtcNow.AddSeconds(-1);
    Check(first.TryAccept(true) && first.IsAccepted, "explicit confirmation writes and reads back");
    var after = DateTimeOffset.UtcNow.AddSeconds(1);
    Check(File.Exists(marker), "acceptance.json saved in the isolated profile");
    var saved = File.ReadAllText(marker);
    var record = JsonNode.Parse(saved)!.AsObject();
    var allowed = new HashSet<string>(StringComparer.Ordinal)
        { "Format", "Scope", "LicenseSha256", "AcceptedUtc", "Decision", "LicenseVersion" };
    Check(allowed.SetEquals(record.Select(p => p.Key)), "only the six offline acceptance fields are persisted");
    Check(record["Format"]!.GetValue<int>() == 1 && record["Decision"]!.GetValue<string>() == "accepted",
        "versioned, affirmative decision");
    var scope = record["Scope"]!.GetValue<string>();
    Check(!string.IsNullOrWhiteSpace(scope) && !scope.Contains(root.Name, StringComparison.OrdinalIgnoreCase)
        && !scope.Contains("private-test-profile", StringComparison.OrdinalIgnoreCase)
        && !scope.Contains('@') && !Path.IsPathRooted(scope), "scope contains no local directory or email address");
    Check(record["LicenseSha256"]!.GetValue<string>() == digest
        && record["LicenseVersion"]!.GetValue<string>() == version, "license title and digest match the source file");
    var timestamp = record["AcceptedUtc"]!.GetValue<DateTimeOffset>();
    Check(timestamp.Offset == TimeSpan.Zero && timestamp >= before && timestamp <= after, "current UTC decision time");
    Check(Open().IsAccepted && File.ReadAllText(marker) == saved, "reload reuses the decision without rewriting it");
    var crlf = new LicenseAcceptance(directory, terms.Replace("\n", "\r\n"));
    Check(crlf.Digest == digest && crlf.IsAccepted, "CRLF and LF represent the same license");
    var changed = new LicenseAcceptance(directory, terms + "Changed body\n");
    Check(changed.Digest != digest && !changed.IsAccepted && !changed.TryAccept(false),
        "different text with the same title requires a new confirmation");
    Check(File.ReadAllText(marker) == saved, "declining a changed license preserves the previous decision");

    void RejectRecord(string text, string reason)
    {
        File.WriteAllText(marker, text);
        var load = Open();
        Check(!load.IsAccepted && !load.TryAccept(false) && File.ReadAllText(marker) == text, reason);
    }
    RejectRecord("", "empty record");
    RejectRecord("{", "truncated record");
    RejectRecord("null", "null record");
    RejectRecord("{}", "blank object");
    foreach (var field in allowed)
    {
        var incomplete = record.DeepClone().AsObject();
        incomplete.Remove(field);
        RejectRecord(incomplete.ToJsonString(), "missing " + field);
    }
    foreach (var (field, invalid) in new (string, JsonNode?)[]
    {
        ("Format", 2), ("Scope", scope + ".other"), ("LicenseSha256", new string('0', 64)),
        ("AcceptedUtc", null), ("AcceptedUtc", ""), ("AcceptedUtc", DateTimeOffset.MinValue.ToString("O")),
        ("Decision", "declined"), ("LicenseVersion", version + " changed"),
    })
    {
        var altered = record.DeepClone().AsObject();
        altered[field] = invalid;
        RejectRecord(altered.ToJsonString(), "invalid " + field);
    }
    Check(Open().TryAccept(true) && Open().IsAccepted, "explicit consent can replace a damaged record");

    // File-as-directory fails consistently even for administrators, without changing ACLs.
    var blocked = Path.Combine(root.FullName, "blocked");
    File.WriteAllText(blocked, "unchanged");
    var offline = new LicenseAcceptance(blocked, terms);
    Check(!offline.IsAccepted && !offline.TryAccept(true) && !offline.IsAccepted,
        "failed write cannot grant in-memory acceptance");
    Check(File.ReadAllText(blocked) == "unchanged", "unwritable target preserved");
    var occupied = Path.Combine(root.FullName, "occupied");
    Directory.CreateDirectory(Path.Combine(occupied, "acceptance.json"));
    var badTarget = new LicenseAcceptance(occupied, terms);
    Check(!badTarget.TryAccept(true) && !new LicenseAcceptance(occupied, terms).IsAccepted,
        "directory instead of marker fails closed on reload");
}
finally
{
    root.Delete(recursive: true);
}

string[] expected = ["LocalToolkit", "Dredgen", "Wayfinder"];
for (var i = 0; i < args.Length; ++i)
{
    var (name, text) = ReadLicense(args[i]);
    Check(name == expected[i], "expected assembly " + expected[i]);
    Check(text == terms, name + " embeds the full repository LICENSE");
}
Console.WriteLine($"PASS LicenseAcceptance · {checks} checks, {args.Length} plugin resources verified");
return 0;
