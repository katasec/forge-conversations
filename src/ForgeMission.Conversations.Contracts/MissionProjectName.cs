namespace ForgeMission.Conversations.Contracts;

/// <summary>The display name rule shared by hosted projects and portable project manifests.</summary>
public static class MissionProjectName
{
    public const string InvalidMessage = "Project name must contain 1 to 120 characters after trimming and no control characters.";

    public static bool TryNormalize(string? value, out string name)
    {
        var trimmed = value?.Trim();
        if (value is null || trimmed is not { Length: > 0 and <= 120 } || value.Any(char.IsControl))
        {
            name = string.Empty;
            return false;
        }

        name = trimmed;
        return true;
    }
}
