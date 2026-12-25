using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Text.Json;
using OpenSteamKitten.Services;

if (args.Length != 4) throw new ArgumentException("Expected full ZIP, full manifest, core ZIP, core manifest.");
using var coreManifest = JsonDocument.Parse(File.ReadAllText(args[3]));
var expectedCoreVersion = coreManifest.RootElement.GetProperty("core").GetString();
int expectedMetadataCount = coreManifest.RootElement.GetProperty("files").EnumerateObject()
    .Count(p => p.Name.StartsWith("Resources/dlls/opensteamtool/", StringComparison.OrdinalIgnoreCase)
        && p.Name.EndsWith(".toml", StringComparison.OrdinalIgnoreCase));
var root = Path.Combine(Path.GetTempPath(), "yutu-release-tests-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
var service = new UpdateService();
const BindingFlags PrivateStatic = BindingFlags.NonPublic | BindingFlags.Static;
const BindingFlags PrivateInstance = BindingFlags.NonPublic | BindingFlags.Instance;
var parse = typeof(UpdateService).GetMethod("TryParseManifest", PrivateStatic)!;
var verify = typeof(UpdateService).GetMethod("VerifyDownloadedPackage", PrivateStatic)!;
var extract = typeof(UpdateService).GetMethod("ExtractCoreFilesFromZip", PrivateInstance)!;
var copy = typeof(InstallService).GetMethod("CopyDirectory", PrivateStatic)!;
void Require(bool condition, string message) { if (!condition) throw new Exception(message); }
try
{
    for (int i = 0; i < 2; ++i)
    {
        var manifest = parse.Invoke(null, new object[] { File.ReadAllText(args[i * 2 + 1]) });
        Require(manifest != null, "Update manifest must parse");
        verify.Invoke(null, new object?[] { args[i * 2], manifest, i == 0 });
        var payload = Path.Combine(root, "payload-" + i);
        extract.Invoke(service, new object[] { args[i * 2], payload });
        int actualMetadataCount = Directory.GetFiles(Path.Combine(payload, "opensteamtool"), "*.toml", SearchOption.AllDirectories).Length;
        Require(expectedMetadataCount > 0 && actualMetadataCount == expectedMetadataCount,
                $"All {expectedMetadataCount} signatures must survive extraction (got {actualMetadataCount})");
        Require(File.Exists(Path.Combine(payload, "maintenance", "Update-Signatures.ps1")), "Updater must survive extraction");
        Require(File.ReadAllText(Path.Combine(payload, "VERSION.txt")).Trim() == expectedCoreVersion,
                "Core version must match the release manifest");

        var steam = Path.Combine(root, "steam-" + i);
        Directory.CreateDirectory(steam);
        File.WriteAllText(Path.Combine(steam, "steam.exe"), "fixture");
        var paths = new SteamPathService();
        typeof(SteamPathService).GetField("_cachedSteamPath", PrivateInstance)!.SetValue(paths, steam);
        var installer = new InstallService(paths);
        Require(!installer.InstalledDllsMatchSource(payload), "Empty installation must not match");
        copy.Invoke(null, new object[] { payload, steam });
        Require(installer.InstalledDllsMatchSource(payload), "Installed payload must match");
        File.Delete(Path.Combine(steam, "maintenance", "Update-Signatures.ps1"));
        Require(!installer.InstalledDllsMatchSource(payload), "Missing maintenance tool must trigger installation");
        copy.Invoke(null, new object[] { payload, steam });
        var signature = Directory.GetFiles(Path.Combine(steam, "opensteamtool"), "*.toml", SearchOption.AllDirectories)[0];
        File.WriteAllText(signature, "broken signature");
        Require(!installer.InstalledDllsMatchSource(payload), "Changed signature must trigger installation");
        Console.WriteLine("PASS: " + (i == 0 ? "full-client" : "core-only") + " manifest, extraction and install matching");
    }
    var badZip = Path.Combine(root, "bad.zip");
    using (var archive = ZipFile.Open(badZip, ZipArchiveMode.Create))
    {
        foreach (var dll in new[] { "OpenSteamTool.dll", "dwmapi.dll", "xinput1_4.dll" })
            using (var writer = new StreamWriter(archive.CreateEntry(dll).Open())) writer.Write("fixture");
        using var escape = new StreamWriter(archive.CreateEntry("maintenance/../../escape.ps1").Open());
        escape.Write("fixture");
    }
    bool rejected = false;
    try { extract.Invoke(service, new object[] { badZip, Path.Combine(root, "bad") }); }
    catch (TargetInvocationException e) when (e.InnerException is InvalidDataException) { rejected = true; }
    Require(rejected && !File.Exists(Path.Combine(root, "escape.ps1")), "Reject maintenance path traversal");
    Console.WriteLine("PASS: reject escaping maintenance path");
}
finally { Directory.Delete(root, recursive: true); }
