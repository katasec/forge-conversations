using ForgeMission.Conversations.Contracts;
using ForgeMission.Core.Runtime;
using System.Security.Cryptography;
using System.Text;

namespace ForgeMission.ConversationHost.Grains;

/// <summary>Maps the launch package to Core's package validator for Host admission.</summary>
internal static class DurableMissionPackageAdmission
{
    internal static bool HasSubscriptionSelection(ValidatedDurableMissionPackage package) =>
        package.SelectedProviders.Values.Any(selection => DurableModelSelection.IsClientProvider(selection.Provider));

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
        if (!DurableMissionPackageValidator.TryValidate(ToCorePackage(package), out var candidate, out reason))
            return false;
        reason = ProviderRejection(launch.Profile, package, candidate!);
        if (reason is not null) return false;
        validated = candidate;
        return true;
    }

    private static string? ProviderRejection(MissionHandsProfile profile, DurableMissionPackage package,
        ValidatedDurableMissionPackage validated)
    {
        if (HasSubscriptionSelection(validated))
            return profile == MissionHandsProfile.NoHands ? null : "A subscription CLI selection requires the NoHands profile.";
        if (package.Selection is { } selection)
            return selection.IsSupported() ? null : "The selected provider and model are not supported for hosted execution.";
        if (package.FormatVersion == DurableMissionPackageValidator.LegacyFormatVersion &&
            validated.ProviderProfileNames is not ([] or [DurableMissionPackageValidator.DefaultProviderProfile or "anthropic"]))
            return "Current durable execution requires at most one provider profile: default or anthropic.";
        return null;
    }

    private static DurableMissionPackageInput ToCorePackage(DurableMissionPackage package) => new(
        package.FormatVersion, package.PackageHash, package.MissionSource, package.RootMissionName, package.RootInputName,
        package.ResolvedExperts.Select(expert => new DurableResolvedExpertInput(expert.Name, expert.LockSource,
            expert.LockPath, expert.LockHash, expert.ExpertMarkdown)).ToArray(),
        package.Assets?.Select(asset => asset is null ? null! : new DurableMissionAssetInput(asset.Path, asset.ContentType,
            asset.Bytes, asset.Sha256)).ToArray())
    {
        Selection = ToCoreSelection(package.Selection),
        ProviderSelections = package.ProviderSelections?.Select(entry => entry is null ? null! :
            new DurableProviderSelection(entry.ProfileName, ToCoreSelection(entry.Selection)!)).ToArray(),
    };

    private static DurableModelSelection? ToCoreSelection(MissionModelSelection? selection) =>
        selection is null ? null : new(selection.Provider, selection.Model);
}
