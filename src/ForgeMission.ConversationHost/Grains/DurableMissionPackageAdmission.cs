using ForgeMission.Conversations.Contracts;
using ForgeMission.Core.Runtime;
using System.Security.Cryptography;
using System.Text;

namespace ForgeMission.ConversationHost.Grains;

/// <summary>Host admission maps the wire value to Core's one package parser/validator. Worker
/// performs the same validation independently before it can construct a provider request.</summary>
internal static class DurableMissionPackageAdmission
{
    internal static bool UsesClientInference(DurableMissionLaunch? launch) =>
        DurableModelSelection.IsClientProvider(launch?.Package?.Selection?.Provider);

    public static bool TryValidate(DurableMissionLaunch? launch, out string? reason)
        => TryValidate(launch, out _, out reason);

    public static bool TryValidate(DurableMissionLaunch? launch, out ValidatedDurableMissionPackage? validated, out string? reason)
    {
        validated = null;
        reason = null;
        if (launch?.Package is not { } package || launch.MissionVersionId == Guid.Empty || launch.VersionNumber <= 0 || !Enum.IsDefined(launch.Profile))
        { reason = "A generic durable run requires an approved immutable launch package."; return false; }
        if (string.IsNullOrWhiteSpace(launch.Definition))
        { reason = "A generic durable launch definition is required."; return false; }
        var definitionHash = "sha256:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(launch.Definition))).ToLowerInvariant();
        // Core already limits a durable mission source to 4 KiB. Host must accept that exact
        // bounded value rather than imposing a narrower, incompatible 1 KiB admission rule.
        if (launch.Definition.Length > 4 * 1024 || !string.Equals(launch.DefinitionHash, definitionHash, StringComparison.OrdinalIgnoreCase))
        { reason = "A generic durable launch definition is invalid or exceeds its checkpoint budget."; return false; }
        if (UsesClientInference(launch))
        {
            if (launch.Profile != MissionHandsProfile.NoHands)
            { reason = "Client inference requires the NoHands profile."; return false; }
        }
        else if (package.Selection is { } selection && !selection.IsSupported())
        { reason = "The selected provider and model are not supported for hosted execution."; return false; }
        if (!DurableMissionPackageValidator.TryValidate(ToCorePackage(package), out validated, out reason))
            return false;
        if (package.Selection is null && (validated!.ProviderProfileNames.Count > 1 || validated.ProviderProfileNames.Any(
                name => name is not (DurableMissionPackageValidator.DefaultProviderProfile or "anthropic"))))
        {
            validated = null;
            reason = "Current durable execution requires at most one provider profile: default or anthropic.";
            return false;
        }
        return true;
    }

    private static DurableMissionPackageInput ToCorePackage(DurableMissionPackage package) => new(
        package.FormatVersion, package.PackageHash, package.MissionSource, package.RootMissionName, package.RootInputName,
        package.ResolvedExperts.Select(expert => new DurableResolvedExpertInput(expert.Name, expert.LockSource,
            expert.LockPath, expert.LockHash, expert.ExpertMarkdown)).ToArray(),
        package.Assets?.Select(asset => asset is null ? null! : new DurableMissionAssetInput(asset.Path, asset.ContentType,
            asset.Bytes, asset.Sha256)).ToArray())
    {
        Selection = package.Selection is { } selection ? new(selection.Provider, selection.Model) : null,
    };
}
