namespace ForgeMission.ConversationHost.Tests;

/// <summary>
/// Cheap, source-level project-boundary tests. These read destination csproj files as plain text
/// relative to the solution root — never load an assembly or walk a transitive dependency graph —
/// so a later dependency change fails here at review time, before it can hide behind a runtime load
/// that only fails deep in some other path.
/// </summary>
public class ConversationContractsBoundaryTests
{
    private static string FindSolutionRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "ForgeMission.Conversations.slnx")))
        {
            dir = dir.Parent;
        }

        if (dir is null)
        {
            throw new InvalidOperationException(
                $"Could not locate ForgeMission.Conversations.slnx by walking up from '{AppContext.BaseDirectory}'.");
        }

        return dir.FullName;
    }

    private static string ReadCsproj(string projectFolder, string csprojFileName)
    {
        var solutionRoot = FindSolutionRoot();
        var path = Path.Combine(solutionRoot, "src", projectFolder, csprojFileName);
        Assert.True(File.Exists(path), $"expected csproj at '{path}'");
        return File.ReadAllText(path);
    }

    private static string ReadTestCsproj(string projectFolder, string csprojFileName)
    {
        var solutionRoot = FindSolutionRoot();
        var path = Path.Combine(solutionRoot, "tests", projectFolder, csprojFileName);
        Assert.True(File.Exists(path), $"expected csproj at '{path}'");
        return File.ReadAllText(path);
    }

    [Fact]
    public void Contracts_HasNoProjectOrPackageReferences()
    {
        var text = ReadCsproj("ForgeMission.Conversations.Contracts", "ForgeMission.Conversations.Contracts.csproj");

        Assert.DoesNotContain("<ProjectReference", text);
        Assert.DoesNotContain("<PackageReference", text);
    }

    [Fact]
    public void Contracts_DoesNotNameHostWorkerOrServerDependencies()
    {
        var text = ReadCsproj("ForgeMission.Conversations.Contracts", "ForgeMission.Conversations.Contracts.csproj");

        Assert.DoesNotContain("ConversationHost", text);
        Assert.DoesNotContain("ConversationWorker", text);
        Assert.DoesNotContain("Orleans", text);
        Assert.DoesNotContain("Azure.", text);
    }

    [Fact]
    public void ConversationHost_ReferencesContractsAndCoreForPackageAdmission_AndNamesTheApprovedOrleansAzurePackages()
    {
        var text = ReadCsproj("ForgeMission.ConversationHost", "ForgeMission.ConversationHost.csproj");

        // Core is the one approved MCL/package parser. Host uses it only to reject immutable
        // durable package content before queue dispatch; it still owns no provider composition.
        var projectReferenceCount = System.Text.RegularExpressions.Regex.Matches(text, "<ProjectReference").Count;
        Assert.Equal(1, projectReferenceCount);
        Assert.Contains("ForgeMission.Conversations.Contracts.csproj", text);
        Assert.DoesNotContain("ForgeMission.Core.csproj", text);
        Assert.Contains("""<PackageReference Include="Katasec.Forge.Mcl.Core" Version="0.10.0" />""", text);

        // The Task-4-approved packages plus Task 5's reminder/Service Bus additions, at their
        // pinned versions — no other Orleans/Azure package, no serializer package/codec of any kind.
        Assert.Contains("""<PackageReference Include="Microsoft.Orleans.Server" Version="10.0.0" />""", text);
        Assert.Contains("""<PackageReference Include="Microsoft.Orleans.Clustering.AzureStorage" Version="10.0.0" />""", text);
        Assert.Contains("""<PackageReference Include="Microsoft.Orleans.EventSourcing" Version="10.0.0" />""", text);
        Assert.DoesNotContain("Microsoft.Orleans.Persistence.AzureStorage", text);
        Assert.Contains("""<PackageReference Include="Microsoft.Orleans.Reminders.AzureStorage" Version="10.0.0" />""", text);
        Assert.Contains("""<PackageReference Include="Azure.Data.Tables" Version="12.11.0" />""", text);
        Assert.Contains("""<PackageReference Include="Azure.Storage.Blobs" Version="12.29.1" />""", text);
        Assert.Contains("""<PackageReference Include="Azure.Identity" Version="1.21.0" />""", text);
        Assert.Contains("""<PackageReference Include="Azure.Messaging.ServiceBus" Version="7.20.2" />""", text);
        Assert.DoesNotContain("Serialization", text);
    }

    [Fact]
    public void ConversationHostTests_NamesTestcontainersAzuriteAndDirectSshNetPinOnly_NoAzureOrleansOrAuditSuppression()
    {
        var text = ReadTestCsproj("ForgeMission.ConversationHost.Tests", "ForgeMission.ConversationHost.Tests.csproj");

        Assert.Contains("""<PackageReference Include="Testcontainers.Azurite" Version="4.13.0" />""", text);
        // Testcontainers.Azurite transitively pulls a vulnerable SSH.NET; a direct pin to the
        // fixed release is the real fix — never a NuGet-audit suppression for a high-severity
        // advisory.
        Assert.Contains("""<PackageReference Include="SSH.NET" Version="2026.0.0" />""", text);
        Assert.Contains("""<PackageReference Include="Katasec.Forge.Mcl.Core" Version="0.10.0" />""", text);
        Assert.DoesNotContain("ForgeMission.Core.csproj", text);
        Assert.DoesNotContain("NU1903", text);
        Assert.DoesNotContain("Orleans", text);
        // Testcontainers.Azurite is the only allowed Azure-named package reference here — "Azure."
        // (with the trailing dot) matches an actual Azure SDK package name, not "Azurite".
        Assert.DoesNotContain("Azure.", text);
    }

    [Fact]
    public void ConversationHostTests_ReferencesOnlyDestinationProjects()
    {
        var text = ReadTestCsproj("ForgeMission.ConversationHost.Tests", "ForgeMission.ConversationHost.Tests.csproj");

        Assert.Equal(2, System.Text.RegularExpressions.Regex.Matches(text, "<ProjectReference").Count);
        Assert.Contains("ForgeMission.Conversations.Contracts.csproj", text);
        Assert.Contains("ForgeMission.ConversationHost.csproj", text);
        Assert.DoesNotContain("ClientRuntime", text);
    }
}
