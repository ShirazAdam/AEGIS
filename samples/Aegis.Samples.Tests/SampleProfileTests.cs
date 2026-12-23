using Aegis.Providers;
using Microsoft.Extensions.Configuration;

namespace Aegis.Samples.Tests;

public sealed class SampleProfileTests
{
    public static TheoryData<string> Profiles() =>
        new(Directory.GetFiles(SampleDirectory(), "appsettings.*.json").Select(Path.GetFileName).Order(StringComparer.Ordinal)!);

    [Theory]
    [MemberData(nameof(Profiles))]
    public void EveryProviderProfileIsAValidRosterWithoutInlineSecrets(string file)
    {
        var configuration = new ConfigurationBuilder().AddJsonFile(Path.Combine(SampleDirectory(), file)).Build();

        var roster = ModelRoster.FromConfiguration(configuration);

        Assert.NotEmpty(roster.Providers);
        Assert.All(roster.Providers, provider =>
            Assert.True(provider.CredentialReference is null || configuration[provider.CredentialReference] is null));
    }

    private static string SampleDirectory()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            var candidate = Path.Combine(directory.FullName, "samples", "Aegis.Samples.AspNet");
            if (Directory.Exists(candidate))
            {
                return candidate;
            }
        }

        throw new DirectoryNotFoundException("The sample ASP.NET project directory was not found.");
    }
}
