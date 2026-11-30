using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Security;
using Microsoft.Win32.SafeHandles;

namespace FlashSearch.Core.Services;

/// <summary>
/// Enforces Windows Access Control Lists (ACLs) using Win32 GetFileSecurityW + AccessCheck
/// to evaluate live permissions without opening file streams, enumerating directories,
/// or hydrating cloud-only placeholder files.
/// </summary>
public sealed class AclSecurityChecker
{
    private const uint OwnerSecurityInformation = 0x00000001;
    private const uint GroupSecurityInformation = 0x00000002;
    private const uint DaclSecurityInformation = 0x00000004;
    private const uint SecurityInfoMask = OwnerSecurityInformation | GroupSecurityInformation | DaclSecurityInformation;

    private const uint TokenDuplicate = 0x0002;
    private const uint TokenQuery = 0x0008;
    private const int SecurityImpersonation = 2;

    private const uint FileReadData = 0x0001; // Also FILE_LIST_DIRECTORY for directories
    private const uint FileReadAttributes = 0x0080;
    private const uint StandardReadControl = 0x00020000;
    private const uint DesiredFileAccess = FileReadData | FileReadAttributes;

    private const int ErrorInsufficientBuffer = 122;
    private const int ErrorAccessDenied = 5;
    private const int ErrorFileNotFound = 2;
    private const int ErrorPathNotFound = 3;

    private static readonly string CurrentUserProfilePath =
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    private static readonly string UsersRootPath =
        Path.GetDirectoryName(CurrentUserProfilePath) ?? @"C:\Users";

    private static readonly GenericMapping FileGenericMapping = new()
    {
        GenericRead = 0x00120089,
        GenericWrite = 0x00120116,
        GenericExecute = 0x001200A0,
        GenericAll = 0x001F01FF
    };

    private static readonly Lazy<SafeAccessTokenHandle?> CachedImpersonationToken = new(CreateImpersonationToken);

    /// <summary>
    /// Checks whether the current user has read/list access to the specified path.
    /// Evaluates live Windows Security Descriptors via AccessCheck so revoked permissions
    /// take effect immediately without opening file handles or hydrating cloud placeholders.
    /// </summary>
    public bool CanCurrentUserAccess(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        // Check if path is inside another user's folder under C:\Users\
        if (path.StartsWith(UsersRootPath, StringComparison.OrdinalIgnoreCase) &&
            !path.StartsWith(CurrentUserProfilePath, StringComparison.OrdinalIgnoreCase))
        {
            string relative = path[UsersRootPath.Length..].TrimStart('\\', '/');
            int nextSlash = relative.IndexOfAny(['\\', '/']);
            string profileRoot = nextSlash > 0
                ? Path.Combine(UsersRootPath, relative[..nextSlash])
                : Path.Combine(UsersRootPath, relative);

            if (!CheckPathAccess(profileRoot, isDirectory: true))
            {
                return false;
            }
        }

        if (Directory.Exists(path))
        {
            return CheckPathAccess(path, isDirectory: true);
        }

        if (!File.Exists(path))
        {
            return false;
        }

        string? dirToCheck = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dirToCheck) && !CheckPathAccess(dirToCheck, isDirectory: true))
        {
            return false;
        }

        return CheckPathAccess(path, isDirectory: false);
    }

    public void Invalidate(string path)
    {
        // Live AccessCheck does not retain allow decisions; kept for API compatibility.
    }

    private static bool CheckPathAccess(string path, bool isDirectory)
    {
        var token = CachedImpersonationToken.Value;
        if (token is null || token.IsInvalid || token.IsClosed)
        {
            return FallbackCheckAccess(path, isDirectory);
        }

        uint needed = 0;
        if (!GetFileSecurityW(path, SecurityInfoMask, IntPtr.Zero, 0, out needed))
        {
            int err = Marshal.GetLastWin32Error();
            if (err == ErrorFileNotFound || err == ErrorPathNotFound)
            {
                return false;
            }

            if (err == ErrorAccessDenied)
            {
                return isDirectory && FallbackCheckAccess(path, isDirectory: true);
            }

            if (err != ErrorInsufficientBuffer || needed == 0)
            {
                return FallbackCheckAccess(path, isDirectory);
            }
        }

        IntPtr sdPtr = Marshal.AllocHGlobal((int)needed);
        try
        {
            if (!GetFileSecurityW(path, SecurityInfoMask, sdPtr, needed, out _))
            {
                int err = Marshal.GetLastWin32Error();
                if (err == ErrorAccessDenied || err == ErrorFileNotFound || err == ErrorPathNotFound)
                {
                    return false;
                }

                return FallbackCheckAccess(path, isDirectory);
            }

            uint privSize = 256;
            IntPtr privPtr = Marshal.AllocHGlobal((int)privSize);
            try
            {
                var mapping = FileGenericMapping;
                if (!AccessCheck(
                        sdPtr,
                        token,
                        DesiredFileAccess,
                        ref mapping,
                        privPtr,
                        ref privSize,
                        out uint grantedAccess,
                        out bool accessStatus))
                {
                    int err = Marshal.GetLastWin32Error();
                    if (err == ErrorInsufficientBuffer && privSize > 0)
                    {
                        Marshal.FreeHGlobal(privPtr);
                        privPtr = Marshal.AllocHGlobal((int)privSize);
                        if (AccessCheck(
                                sdPtr,
                                token,
                                DesiredFileAccess,
                                ref mapping,
                                privPtr,
                                ref privSize,
                                out grantedAccess,
                                out accessStatus))
                        {
                            return accessStatus && (grantedAccess & FileReadData) != 0;
                        }
                    }

                    return FallbackCheckAccess(path, isDirectory);
                }

                return accessStatus && (grantedAccess & FileReadData) != 0;
            }
            finally
            {
                Marshal.FreeHGlobal(privPtr);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(sdPtr);
        }
    }

    private const FileAttributes CloudDehydratedMask =
        FileAttributes.Offline |
        (FileAttributes)0x00040000 | // FILE_ATTRIBUTE_RECALL_ON_OPEN
        (FileAttributes)0x00400000;  // FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS

    private static bool FallbackCheckAccess(string path, bool isDirectory)
    {
        try
        {
            if (isDirectory)
            {
                if (!Directory.Exists(path)) return false;
                using var enumerator = Directory.EnumerateFileSystemEntries(path).GetEnumerator();
                _ = enumerator.MoveNext();
                return true;
            }

            var attrs = File.GetAttributes(path);
            if ((attrs & CloudDehydratedMask) != 0)
            {
                return true;
            }

            using var fs = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            return true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or SecurityException)
        {
            return false;
        }
        catch (IOException ex)
        {
            const int HResultSharingViolation = unchecked((int)0x80070020);
            return !isDirectory && ex.HResult == HResultSharingViolation;
        }
    }

    private static SafeAccessTokenHandle? CreateImpersonationToken()
    {
        try
        {
            if (!OpenProcessToken(GetCurrentProcess(), TokenDuplicate | TokenQuery, out var processToken))
            {
                return null;
            }

            using (processToken)
            {
                if (!DuplicateToken(processToken, SecurityImpersonation, out var impersonationToken))
                {
                    return null;
                }

                return impersonationToken;
            }
        }
        catch
        {
            return null;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct GenericMapping
    {
        public uint GenericRead;
        public uint GenericWrite;
        public uint GenericExecute;
        public uint GenericAll;
    }

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(
        IntPtr processHandle,
        uint desiredAccess,
        out SafeAccessTokenHandle tokenHandle);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DuplicateToken(
        SafeAccessTokenHandle existingTokenHandle,
        int impersonationLevel,
        out SafeAccessTokenHandle duplicateTokenHandle);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileSecurityW(
        string lpFileName,
        uint requestedInformation,
        IntPtr pSecurityDescriptor,
        uint nLength,
        out uint lpnLengthNeeded);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AccessCheck(
        IntPtr pSecurityDescriptor,
        SafeAccessTokenHandle clientToken,
        uint desiredAccess,
        ref GenericMapping genericMapping,
        IntPtr privilegeSet,
        ref uint privilegeSetLength,
        out uint grantedAccess,
        [MarshalAs(UnmanagedType.Bool)] out bool accessStatus);
}
