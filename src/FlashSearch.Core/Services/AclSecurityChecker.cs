using System;
using System.IO;
using System.Security;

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

    /// <summary>
    /// Checks whether the current user has access to the specified path.
    /// Returns true if accessible, false if access is denied by Windows ACLs.
    /// Evaluates live ACLs so revoked permissions take effect immediately.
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

            if (!TestDirectoryAccess(profileRoot))
            {
                return false;
            }
        }

        if (Directory.Exists(path))
        {
            return TestDirectoryAccess(path);
        }

        string? dirToCheck = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dirToCheck) && !TestDirectoryAccess(dirToCheck))
        {
            return false;
        }

        return File.Exists(path) ? TestFileAccess(path) : !string.IsNullOrEmpty(dirToCheck);
    }

    public void Invalidate(string path)
    {
        // Live ACL checks do not retain allow decisions; kept for API compatibility.
    }

    private static bool TestDirectoryAccess(string directoryPath)
    {
        try
        {
            if (!Directory.Exists(directoryPath)) return false;

            // Probe directory enumeration permission
            using var enumerator = Directory.EnumerateFileSystemEntries(directoryPath).GetEnumerator();
            _ = enumerator.MoveNext();
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
        catch (SecurityException)
        {
            return false;
        }
        catch (IOException)
        {
            return false;
        }
    }

    private static bool TestFileAccess(string filePath)
    {
        try
        {
            using var fs = new FileStream(
                filePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
        catch (SecurityException)
        {
            return false;
        }
        catch (IOException)
        {
            // File may be exclusively locked by another process; not an ACL denial.
            return File.Exists(filePath);
        }
    }
}
