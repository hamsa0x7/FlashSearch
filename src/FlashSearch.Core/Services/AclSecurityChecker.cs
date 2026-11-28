using System;
using System.Collections.Concurrent;
using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;

namespace FlashSearch.Core.Services;

/// <summary>
/// Enforces Windows Access Control Lists (ACLs) to prevent users from seeing
/// unauthorized files (e.g. from other user profiles under C:\Users\).
/// </summary>
public sealed class AclSecurityChecker
{
    private static readonly string CurrentUserProfilePath =
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    private static readonly string UsersRootPath =
        Path.GetDirectoryName(CurrentUserProfilePath) ?? @"C:\Users";

    private readonly ConcurrentDictionary<string, bool> _accessCache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Checks whether the current user has access to the specified path.
    /// Returns true if accessible, false if access is denied by Windows ACLs.
    /// </summary>
    public bool CanCurrentUserAccess(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;

        // Check if path is inside another user's folder under C:\Users\
        if (path.StartsWith(UsersRootPath, StringComparison.OrdinalIgnoreCase) &&
            !path.StartsWith(CurrentUserProfilePath, StringComparison.OrdinalIgnoreCase))
        {
            string relative = path[UsersRootPath.Length..].TrimStart('\\', '/');
            int nextSlash = relative.IndexOfAny(new[] { '\\', '/' });
            string profileRoot = nextSlash > 0
                ? Path.Combine(UsersRootPath, relative[..nextSlash])
                : Path.Combine(UsersRootPath, relative);

            if (_accessCache.TryGetValue(profileRoot, out bool profileCached))
            {
                return profileCached;
            }

            bool profileAccessible = TestDirectoryAccess(profileRoot);
            _accessCache.TryAdd(profileRoot, profileAccessible);
            return profileAccessible;
        }

        string? dirToCheck = Directory.Exists(path) ? path : Path.GetDirectoryName(path);
        if (string.IsNullOrEmpty(dirToCheck))
        {
            return true;
        }

        if (_accessCache.TryGetValue(dirToCheck, out bool cached))
        {
            return cached;
        }

        bool accessible = TestDirectoryAccess(dirToCheck);
        _accessCache.TryAdd(dirToCheck, accessible);
        return accessible;
    }

    public void Invalidate(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        _accessCache.TryRemove(path, out _);
        string? parent = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(parent))
        {
            _accessCache.TryRemove(parent, out _);
        }
    }

    private static bool TestDirectoryAccess(string directoryPath)
    {
        try
        {
            if (!Directory.Exists(directoryPath)) return false;

            // Probe directory enumeration permission
            _ = Directory.EnumerateFileSystemEntries(directoryPath).GetEnumerator().MoveNext();
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
        catch (System.Security.SecurityException)
        {
            return false;
        }
        catch (IOException)
        {
            return false;
        }
    }
}
