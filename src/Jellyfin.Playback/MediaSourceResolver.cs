using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Jellyfin.Playback;

/// <summary>Resolves selections into read-only, pinned Linux file handles within a user's roots.</summary>
public sealed class MediaSourceResolver(PlaybackOptions options)
{
    public OpenedMedia Open(string user, FileSelection selection)
    {
        if (!LazyCatIdentity.IsValidUser(user))
        {
            throw new PlaybackException(401, "invalid_identity");
        }

        var roots = new List<string> { Path.Combine(options.HomeRoot, user), Path.Combine(options.RemoteRoot, user) };
        if (options.AdditionalRoots.TryGetValue(user, out var extra))
        {
            roots.AddRange(extra);
        }

        var supplied = string.IsNullOrWhiteSpace(selection.RealPath) ? selection.Filename : selection.RealPath;
        if (string.IsNullOrWhiteSpace(supplied) || supplied.IndexOfAny(['\0', '\r', '\n']) >= 0 || supplied.Contains('\\', StringComparison.Ordinal))
        {
            throw new PlaybackException(400, "invalid_file_selection");
        }

        // URL inputs require a separately authenticated source adapter. Never fetch arbitrary URLs.
        if (supplied.Contains("://", StringComparison.Ordinal))
        {
            throw new PlaybackException(422, "unmounted_source_not_supported");
        }

        string full;
        if (supplied.StartsWith("/lzcapp/", StringComparison.Ordinal) || roots.Any(r => IsWithin(Path.GetFullPath(r), supplied)))
        {
            full = Path.GetFullPath(supplied);
        }
        else
        {
            // filename is a path relative to this user's home, even when it has a leading slash.
            full = Path.GetFullPath(Path.Combine(roots[0], supplied.TrimStart('/')));
        }

        // LazyCat exposes remote mounts via a platform symlink in the user's home.
        // Translate the known alias lexically; openat2 still refuses arbitrary symlinks.
        var home = Path.GetFullPath(roots[0]);
        var remoteAlias = Path.Combine(home, ".remotefs");
        var mediaAlias = Path.Combine(home, ".media");
        if (IsWithin(remoteAlias, full))
        {
            full = Path.GetFullPath(Path.Combine(roots[1], Path.GetRelativePath(remoteAlias, full)));
        }
        else if (IsWithin(mediaAlias, full))
        {
            full = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(options.RemoteRoot)!, Path.GetRelativePath(mediaAlias, full)));
        }

        var root = roots.Select(Path.GetFullPath).Where(r => IsWithin(r, full)).OrderByDescending(r => r.Length).FirstOrDefault();
        if (root is null)
        {
            throw new PlaybackException(403, "file_outside_authorized_roots");
        }

        // A different owner is acceptable only through the recipient's platform share mount.
        // Never translate owner metadata into a path under the owner's private home.
        var sharedRoot = Path.Combine(Path.GetFullPath(roots[0]), ".shared-center");
        if (!string.IsNullOrEmpty(selection.Owner) && !string.Equals(selection.Owner, user, StringComparison.Ordinal)
            && !IsWithin(sharedRoot, full))
        {
            throw new PlaybackException(403, "shared_source_requires_recipient_path");
        }

        var handle = LinuxReadOnlyFile.Open(root, Path.GetRelativePath(root, full));
        try
        {
            var stream = new FileStream(handle, FileAccess.Read);
            if (!stream.CanSeek)
            {
                stream.Dispose();
                throw new PlaybackException(422, "source_not_seekable");
            }

            var length = stream.Length;
            var identity = LinuxReadOnlyFile.Identity(handle);
            var stamp = identity.ModifiedTicks;
            var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{user}\n{full}\n{length}\n{stamp}\n{identity.Inode}")));
            return new OpenedMedia(stream, full, key, length, stamp);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    internal static bool IsWithin(string root, string path)
        => path.StartsWith(root.TrimEnd('/') + '/', StringComparison.Ordinal);
}
