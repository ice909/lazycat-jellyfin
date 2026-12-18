namespace Jellyfin.Playback;

public static class LazyCatIdentity
{
    public static string RequireUser(HttpContext context)
        => context.Items["PlaybackUser"] as string ?? throw new PlaybackException(401, "login_required");

    public static bool IsValidUser(string? user)
        => user is { Length: > 0 and <= 128 } && user is not "." and not ".."
            && user.All(c => char.IsLetterOrDigit(c) || c is '_' or '@' or '.' or '-');
}
