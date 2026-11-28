// SPDX-License-Identifier: GPL-3.0-only
using EncoDeck.Platform.Lhdc;

namespace EncoDeck.Tests.Platform;

public sealed class LhdcBackendTests
{
    [Theory]
    [InlineData(22050, 24, 400)]
    [InlineData(48000, 32, 400)]
    [InlineData(48000, 24, -1)]
    public void RejectsUnsupportedFormatsBeforeStartingDeployment(int rate, int bits, int kbps) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => LhdcBackend.ModeCommand("C:/runtime", "BTHENUM\\device", true, new(rate, bits, kbps), "C:/result.json"));

    [Theory]
    // 44.1 kHz uses 240 and 480 where every other rate uses 256 and 500, so the
    // bitrates of the other rate must not be accepted at 44.1 kHz.
    [InlineData(44100, 240, true)]
    [InlineData(44100, 480, true)]
    [InlineData(44100, 256, false)]
    [InlineData(44100, 500, false)]
    [InlineData(48000, 256, true)]
    [InlineData(48000, 500, true)]
    [InlineData(48000, 240, false)]
    [InlineData(48000, 480, false)]
    [InlineData(96000, 400, true)]
    [InlineData(192000, 1000, true)]
    public void AcceptsOnlyTheBitratesTheEncoderHasAtThatSampleRate(int rate, int kbps, bool allowed) =>
        Assert.Equal(allowed, LhdcProfile.AllowsBitrate(rate, kbps));

    [Theory]
    [InlineData(44100, 24, 240)]
    [InlineData(48000, 24, 256)]
    public void AcceptsTheRateSpecificBitrateInAProfile(int rate, int bits, int kbps)
    {
        var profile = new LhdcProfile(rate, bits, kbps);
        profile.Validate();
    }

    [Theory]
    [InlineData(44100, 24, 500)]
    [InlineData(48000, 24, 480)]
    public void RejectsTheOtherRatesBitrateInAProfile(int rate, int bits, int kbps) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => new LhdcProfile(rate, bits, kbps).Validate());

    [Fact]
    public void QuotesDeviceAndPathsAsLiterals()
    {
        string command = LhdcBackend.ModeCommand("C:/O'Brien/runtime", "BTHENUM\\device'; Write-Host injected; 'x", true, new(), "C:/O'Brien/result.json");
        Assert.Contains("C:/O''Brien", command);
        Assert.Contains("-DeviceInstance 'BTHENUM\\device''; Write-Host injected; ''x'", command);
        Assert.Contains("-Mode LHDC", command);
    }

    private static string Runtime(out string script)
    {
        string root = Path.Combine(Path.GetTempPath(), "encodeck-lhdc-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "scripts"));
        Directory.CreateDirectory(Path.Combine(root, "runtime", "powershell"));
        script = Path.Combine(root, "scripts", "Set-AudioMode.ps1");
        File.WriteAllText(script, "param()");
        File.WriteAllText(Path.Combine(root, "runtime", "powershell", "pwsh.exe"), "pwsh");
        // As build/build-lhdc.ps1 writes it: every file but the list itself, forward slashes, upper-case hashes.
        var entries = Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).Select(f => new
        {
            Path = Path.GetRelativePath(root, f).Replace('\\', '/'),
            SHA256 = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(f))),
        });
        File.WriteAllText(Path.Combine(root, "checksums.json"), System.Text.Json.JsonSerializer.Serialize(entries));
        return root;
    }

    [Fact]
    public void AnUnchangedRuntimeVerifies()
    {
        string root = Runtime(out _);
        try { LhdcComponent.VerifyFiles(root); }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Theory]
    [InlineData("changed")]
    [InlineData("added")]
    [InlineData("removed")]
    [InlineData("no list")]
    public async Task AnAlteredRuntimeIsNotRunAsAdministrator(string change)
    {
        string root = Runtime(out string script);
        try
        {
            switch (change)
            {
                case "changed": File.AppendAllText(script, "; Start-Process calc"); break;
                // pwsh.exe would load a DLL placed next to it.
                case "added": File.WriteAllText(Path.Combine(root, "runtime", "powershell", "version.dll"), "x"); break;
                case "removed": File.Delete(script); break;
                default: File.Delete(Path.Combine(root, "checksums.json")); break;
            }
            Assert.Throws<InvalidDataException>(() => LhdcComponent.VerifyFiles(root));
            // The deployment stops before the administrator prompt (it would otherwise fail to start "pwsh.exe").
            var backend = new LhdcBackend(root, Path.Combine(root, "..", Path.GetFileName(root) + "-results"));
            await Assert.ThrowsAsync<InvalidDataException>(() => backend.ApplyAsync("BTHENUM\\device", true, new()));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
            string results = root + "-results";
            if (Directory.Exists(results)) Directory.Delete(results, recursive: true);
        }
    }

    [Fact]
    public async Task QueryCannotInvokeMutatingCommands()
    {
        var backend = new LhdcBackend("missing", "missing");
        await Assert.ThrowsAsync<ArgumentException>(() => backend.QueryAsync(null, "hires", "on"));
    }

    [Fact]
    public async Task TheLiveBitrateQueryIsAllowed()
    {
        // The panel polls the published bitrate while the earbuds play. The
        // command reads the registry alone, so it does not query the radio the
        // stream runs on, and it has to stay reachable for the read-only query.
        var backend = new LhdcBackend("missing", "missing");
        var error = await Record.ExceptionAsync(() => backend.QueryAsync(null, "active-bitrate"));
        Assert.NotNull(error);
        // A rejected command throws before the host is started, so anything
        // other than that means the query was accepted and then attempted.
        Assert.IsNotType<ArgumentException>(error);
    }
}
