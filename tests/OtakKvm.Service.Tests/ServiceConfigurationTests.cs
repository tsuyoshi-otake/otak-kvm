using Microsoft.Extensions.Configuration;
using OtakKvm.Service;

namespace OtakKvm.Service.Tests;

/// <summary>
/// appsettings &lt; active profile &lt; environment &lt; command line
/// (<see cref="ServiceConfiguration"/>). Before, the profile came last, so
/// saving any profile in the App silently undid an administrator's
/// environment setting such as <c>SameSubnetOnly=true</c>.
/// </summary>
public sealed class ServiceConfigurationTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "otak-kvm-tests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch
        {
            // best-effort cleanup
        }
    }

    [Fact]
    public void Override_BeatsTheActiveProfile_AndTheProfileBeatsAppsettings()
    {
        var profiles = new ProfileStore(_root);
        profiles.Save("home", new OtakKvmOptions { LegacyListenPort = 16101, NativeListenPort = 16201 });
        profiles.SetActive("home");
        var builder = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["OtakKvm:LegacyListenPort"] = "15101",
            ["OtakKvm:NativeListenPort"] = "15201",
            ["OtakKvm:SameSubnetOnly"] = "false",
        });

        var layer = ServiceConfiguration.AddActiveProfile(builder, profiles, Overrides(new()
        {
            ["OtakKvm:SameSubnetOnly"] = "true",
            ["OtakKvm:NativeListenPort"] = "17201",
        }));
        var opts = builder.Build().GetSection(OtakKvmOptions.SectionName).Get<OtakKvmOptions>()!;

        layer.State.ShouldBe(ProfileLayerState.Loaded);
        layer.Name.ShouldBe("home");
        opts.LegacyListenPort.ShouldBe(16101);   // profile over appsettings
        opts.NativeListenPort.ShouldBe(17201);   // override over profile
        opts.SameSubnetOnly.ShouldBeTrue();      // override survives a profile save
    }

    [Fact]
    public void OldProfileFile_WithNonProfileMembers_CannotOverrideThem()
    {
        // Profiles written before the profile DTO carried every option.
        var profiles = new ProfileStore(_root);
        File.WriteAllText(Path.Combine(profiles.ProfilesDirectory, "old.json"),
            """{"LegacyListenPort":16101,"SameSubnetOnly":false,"Diagnostics":{"Enabled":false}}""");
        profiles.SetActive("old");
        var builder = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["OtakKvm:SameSubnetOnly"] = "true",
            ["OtakKvm:Diagnostics:Enabled"] = "true",
        });

        ServiceConfiguration.AddActiveProfile(builder, profiles, _ => { });
        var opts = builder.Build().GetSection(OtakKvmOptions.SectionName).Get<OtakKvmOptions>()!;

        opts.LegacyListenPort.ShouldBe(16101);
        opts.SameSubnetOnly.ShouldBeTrue();
        opts.Diagnostics.Enabled.ShouldBeTrue();
    }

    [Fact]
    public void NoActiveProfile_StillAddsTheOverrides()
    {
        var builder = new ConfigurationBuilder();

        var layer = ServiceConfiguration.AddActiveProfile(builder, new ProfileStore(_root), Overrides(new()
        {
            ["OtakKvm:CaptureInput"] = "true",
        }));

        layer.State.ShouldBe(ProfileLayerState.NoneActive);
        builder.Build()["OtakKvm:CaptureInput"].ShouldBe("true");
    }

    [Fact]
    public void MissingProfileFile_IsReported()
    {
        var profiles = new ProfileStore(_root);
        profiles.Save("gone", new OtakKvmOptions());
        profiles.SetActive("gone");
        File.Delete(Path.Combine(profiles.ProfilesDirectory, "gone.json"));

        ServiceConfiguration.AddActiveProfile(new ConfigurationBuilder(), profiles, _ => { })
            .State.ShouldBe(ProfileLayerState.Missing);
    }

    [Fact]
    public void UnreadableProfileFile_IsSkippedAndReported()
    {
        var profiles = new ProfileStore(_root);
        profiles.Save("broken", new OtakKvmOptions());
        profiles.SetActive("broken");
        File.WriteAllText(Path.Combine(profiles.ProfilesDirectory, "broken.json"), "{ not json");
        var builder = new ConfigurationBuilder();

        var layer = ServiceConfiguration.AddActiveProfile(builder, profiles, _ => { });

        layer.State.ShouldBe(ProfileLayerState.Unreadable);
        layer.Error.ShouldNotBeNull();
        Should.NotThrow(() => builder.Build());
    }

    [Fact]
    public void FindLocks_ListsTheTopLevelOtakKvmKeysOfTheOverridesOnly()
    {
        var locks = ServiceConfiguration.FindLocks(Overrides(new()
        {
            ["OtakKvm:SameSubnetOnly"] = "true",
            ["OtakKvm:Diagnostics:Enabled"] = "false",
            ["OtakKvm:Diagnostics:MinimumLevel"] = "Debug",
            ["Logging:LogLevel:Default"] = "Warning",
        }));

        locks.Keys.ShouldBe(["Diagnostics", "SameSubnetOnly"]);
    }

    [Fact]
    public void FindLocks_NoOverrides_IsEmpty()
    {
        ServiceConfiguration.FindLocks(_ => { }).Keys.ShouldBeEmpty();
    }

    private static Action<IConfigurationBuilder> Overrides(Dictionary<string, string?> values) =>
        config => config.AddInMemoryCollection(values);
}
