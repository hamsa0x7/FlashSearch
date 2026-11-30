using System;
using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;
using FlashSearch.Core.Interfaces;
using FlashSearch.Core.Models;
using FlashSearch.Core.Services;
using Xunit;

namespace FlashSearch.Tests;

public class AclSecurityCheckerTests
{
    private readonly AclSecurityChecker _checker = new();

    [Fact]
    public void CanCurrentUserAccess_CurrentUserProfile_ReturnsTrue()
    {
        // Arrange
        string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string myDocs = Path.Combine(userProfile, "Documents");

        // Act & Assert
        Assert.True(_checker.CanCurrentUserAccess(userProfile));
        Assert.True(_checker.CanCurrentUserAccess(myDocs));
    }

    [Fact]
    public void CanCurrentUserAccess_EmptyOrNullPath_ReturnsFalse()
    {
        // Act & Assert
        Assert.False(_checker.CanCurrentUserAccess(string.Empty));
        Assert.False(_checker.CanCurrentUserAccess("   "));
    }

    [Fact]
    public void CanCurrentUserAccess_StandardDriveRoots_ReturnsTrue()
    {
        string systemRoot = Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\";
        Assert.True(_checker.CanCurrentUserAccess(systemRoot));

        foreach (char drive in "ZYXWVUTSRQPONMLKJIHGFEDCBA")
        {
            string candidate = $"{drive}:\\";
            if (!Directory.Exists(candidate))
            {
                Assert.False(_checker.CanCurrentUserAccess(candidate));
                break;
            }
        }
    }

    [Fact]
    public async Task Engine_ShouldFailClosed_WhenRealWindowsAclDeniesAccessAfterIndexing()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "flashsearch-acl-test-" + Guid.NewGuid().ToString("N"));
        string restrictedDir = Path.Combine(tempRoot, "restricted");
        string secretFile = Path.Combine(restrictedDir, "acl-secret-report.txt");
        Directory.CreateDirectory(restrictedDir);
        await File.WriteAllTextAsync(secretFile, "confidential");

        var currentUser = WindowsIdentity.GetCurrent().User!;
        var denyRule = new FileSystemAccessRule(
            currentUser,
            FileSystemRights.ReadData | FileSystemRights.ListDirectory,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
            PropagationFlags.None,
            AccessControlType.Deny);

        try
        {
            using var engine = new FileSystemSearchEngine(new FileSystemSearchEngineOptions
            {
                InitialRoots = [tempRoot],
                LoadPersistedRoots = false,
                UseWindowsSearch = false,
                UseNtfsMft = false,
                EnableWatchers = false
            });
            await engine.InitializeAsync();
            Assert.Single(await engine.SearchAsync(new SearchQuery("acl-secret-report")));

            // Revoke read/list access via real Windows ACL
            var dirInfo = new DirectoryInfo(restrictedDir);
            var security = dirInfo.GetAccessControl();
            security.AddAccessRule(denyRule);
            dirInfo.SetAccessControl(security);

            // FileSystemSearchEngine must fail closed without manual cache invalidation
            Assert.False(_checker.CanCurrentUserAccess(secretFile));
            Assert.Empty(await engine.SearchAsync(new SearchQuery("acl-secret-report")));
        }
        finally
        {
            try
            {
                var dirInfo = new DirectoryInfo(restrictedDir);
                if (dirInfo.Exists)
                {
                    var security = dirInfo.GetAccessControl();
                    security.RemoveAccessRule(denyRule);
                    dirInfo.SetAccessControl(security);
                }
            }
            catch
            {
                // Best-effort ACL restore before cleanup
            }

            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }
}
