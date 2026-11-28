using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Google.Apis.Auth.OAuth2;
using Google.Apis.Drive.v3;
using Google.Apis.Drive.v3.Data;
using Google.Apis.Services;
using Google.Apis.Upload;
using Google.Apis.Util.Store;
using Newtonsoft.Json;

namespace FlashSearch.Core.Services;

public sealed class GoogleDriveUploadService
{
    private const string UploadRootName = "FlashSearch Drops";
    private const string FolderMimeType = "application/vnd.google-apps.folder";
    private static readonly string[] Scopes = [DriveService.Scope.DriveFile];

    public async Task<DriveUploadResult> UploadAsync(
        string clientSecretsPath,
        IReadOnlyList<DriveUploadFile> files,
        IProgress<DriveUploadProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(clientSecretsPath);
        ArgumentNullException.ThrowIfNull(files);
        if (files.Count == 0)
        {
            return new DriveUploadResult(0);
        }

        GoogleClientSecrets clientSecrets;
        await using (var secretsStream = new FileStream(clientSecretsPath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            using var document = await JsonDocument.ParseAsync(secretsStream, cancellationToken: cancellationToken).ConfigureAwait(false);
            var validDesktopConfig = document.RootElement.ValueKind == JsonValueKind.Object &&
                                    document.RootElement.TryGetProperty("installed", out var installed) &&
                                    installed.ValueKind == JsonValueKind.Object &&
                                    !document.RootElement.TryGetProperty("web", out _) &&
                                    installed.TryGetProperty("client_id", out var clientId) &&
                                    clientId.ValueKind == JsonValueKind.String &&
                                    !string.IsNullOrWhiteSpace(clientId.GetString()) &&
                                    installed.TryGetProperty("client_secret", out var clientSecret) &&
                                    clientSecret.ValueKind == JsonValueKind.String &&
                                    !string.IsNullOrWhiteSpace(clientSecret.GetString());
            if (!validDesktopConfig)
            {
                throw new InvalidDataException("Select a Google OAuth client JSON file for a Desktop app.");
            }

            secretsStream.Position = 0;
            clientSecrets = await GoogleClientSecrets.FromStreamAsync(secretsStream, cancellationToken).ConfigureAwait(false);
        }

        if (string.IsNullOrWhiteSpace(clientSecrets.Secrets.ClientId) ||
            string.IsNullOrWhiteSpace(clientSecrets.Secrets.ClientSecret))
        {
            throw new InvalidDataException("Select a Google OAuth client JSON file for a Desktop app.");
        }

        var tokenStore = new CredentialManagerTokenStore(clientSecrets.Secrets.ClientId);
        var credential = await GoogleWebAuthorizationBroker.AuthorizeAsync(
            clientSecrets.Secrets,
            Scopes,
            Environment.UserName,
            cancellationToken,
            tokenStore).ConfigureAwait(false);

        using var drive = new DriveService(new BaseClientService.Initializer
        {
            HttpClientInitializer = credential,
            ApplicationName = "FlashSearch"
        });

        var totalBytes = files.Sum(file => new FileInfo(file.FullPath).Length);
        long uploadedBytes = 0;
        var uploadedFiles = 0;
        var folderCache = new Dictionary<(string ParentId, string Name), string>();
        var rootFolderId = await FindOrCreateFolderAsync(drive, UploadRootName, "root", folderCache, cancellationToken)
            .ConfigureAwait(false);
        progress?.Report(new DriveUploadProgress(0, files.Count, 0, totalBytes));

        foreach (var file in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var parts = file.RelativePath.Split(
                [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0)
            {
                continue;
            }

            var parentId = rootFolderId;
            foreach (var folderName in parts.Take(parts.Length - 1))
            {
                parentId = await FindOrCreateFolderAsync(drive, folderName, parentId, folderCache, cancellationToken)
                    .ConfigureAwait(false);
            }

            var fileInfo = new FileInfo(file.FullPath);
            await using var input = new FileStream(file.FullPath, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, 256 * 1024, FileOptions.SequentialScan);
            var metadata = new Google.Apis.Drive.v3.Data.File
            {
                Name = parts[^1],
                Parents = [parentId]
            };
            var upload = drive.Files.Create(metadata, input, "application/octet-stream");
            upload.ChunkSize = ResumableUpload.MinimumChunkSize;
            upload.ProgressChanged += update =>
            {
                var currentBytes = Math.Min(fileInfo.Length, update.BytesSent);
                progress?.Report(new DriveUploadProgress(
                    uploadedFiles,
                    files.Count,
                    uploadedBytes + currentBytes,
                    totalBytes));
            };

            var result = await upload.UploadAsync(cancellationToken).ConfigureAwait(false);
            if (result.Status != UploadStatus.Completed)
            {
                throw result.Exception ?? new IOException($"Google Drive upload did not complete for {file.FullPath}.");
            }

            uploadedFiles++;
            uploadedBytes += fileInfo.Length;
            progress?.Report(new DriveUploadProgress(uploadedFiles, files.Count, uploadedBytes, totalBytes));
        }

        return new DriveUploadResult(uploadedFiles);
    }

    private static async Task<string> FindOrCreateFolderAsync(
        DriveService drive,
        string name,
        string parentId,
        Dictionary<(string ParentId, string Name), string> folderCache,
        CancellationToken cancellationToken)
    {
        var cacheKey = (parentId, name);
        if (folderCache.TryGetValue(cacheKey, out var cachedId))
        {
            return cachedId;
        }

        var escapedName = name.Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("'", "\\'", StringComparison.Ordinal);
        var list = drive.Files.List();
        list.Q = $"'{parentId}' in parents and name = '{escapedName}' and mimeType = '{FolderMimeType}' and trashed = false";
        list.PageSize = 10;
        list.Fields = "files(id,name)";
        var existing = await list.ExecuteAsync(cancellationToken).ConfigureAwait(false);
        var folderId = existing.Files?.FirstOrDefault()?.Id;
        if (!string.IsNullOrEmpty(folderId))
        {
            folderCache[cacheKey] = folderId;
            return folderId;
        }

        var folder = new Google.Apis.Drive.v3.Data.File
        {
            Name = name,
            MimeType = FolderMimeType,
            Parents = [parentId]
        };
        var created = await drive.Files.Create(folder).ExecuteAsync(cancellationToken).ConfigureAwait(false);
        var createdId = created.Id ?? throw new IOException($"Google Drive did not return an ID for folder '{name}'.");
        folderCache[cacheKey] = createdId;
        return createdId;
    }

    private sealed class CredentialManagerTokenStore(string clientId) : IDataStore
    {
        private readonly string _clientId = clientId;
        private const uint GenericCredential = 1;
        private const uint LocalMachinePersistence = 2;
        private const int ErrorNotFound = 1168;
        private const string TargetPrefix = "FlashSearch.GoogleDrive.";

        public Task StoreAsync<T>(string key, T value)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(key);
            var target = GetTarget<T>(key);
            var secret = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(value));
            try
            {
                var credential = new NativeCredential
                {
                    Type = GenericCredential,
                    TargetName = target,
                    CredentialBlobSize = checked((uint)secret.Length),
                    CredentialBlob = Marshal.AllocHGlobal(secret.Length),
                    Persist = LocalMachinePersistence,
                    UserName = Environment.UserName
                };
                try
                {
                    Marshal.Copy(secret, 0, credential.CredentialBlob, secret.Length);
                    if (!CredWriteW(ref credential, 0))
                    {
                        throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not store the Google Drive token in Windows Credential Manager.");
                    }
                }
                finally
                {
                    ZeroAndFree(credential.CredentialBlob, secret.Length);
                }
            }
            finally
            {
                CryptographicOperations.ZeroMemory(secret);
            }

            return Task.CompletedTask;
        }

        public Task DeleteAsync<T>(string key)
        {
            if (!CredDeleteW(GetTarget<T>(key), GenericCredential, 0))
            {
                var error = Marshal.GetLastWin32Error();
                if (error != ErrorNotFound) throw new Win32Exception(error);
            }
            return Task.CompletedTask;
        }

        public Task<T?> GetAsync<T>(string key)
        {
            if (!CredReadW(GetTarget<T>(key), GenericCredential, 0, out var credentialPointer))
            {
                var error = Marshal.GetLastWin32Error();
                if (error == ErrorNotFound) return Task.FromResult<T?>(default);
                throw new Win32Exception(error, "Could not read the Google Drive token from Windows Credential Manager.");
            }

            try
            {
                var credential = Marshal.PtrToStructure<NativeCredential>(credentialPointer);
                var secret = new byte[credential.CredentialBlobSize];
                Marshal.Copy(credential.CredentialBlob, secret, 0, secret.Length);
                try
                {
                    return Task.FromResult(JsonConvert.DeserializeObject<T>(Encoding.UTF8.GetString(secret)));
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(secret);
                }
            }
            finally
            {
                CredFree(credentialPointer);
            }
        }

        public Task ClearAsync()
        {
            if (!CredEnumerateW(TargetPrefix + "*", 0, out var count, out var credentialsPointer))
            {
                var error = Marshal.GetLastWin32Error();
                if (error == ErrorNotFound) return Task.CompletedTask;
                throw new Win32Exception(error, "Could not enumerate Google Drive tokens in Windows Credential Manager.");
            }

            try
            {
                for (var index = 0; index < count; index++)
                {
                    var credentialPointer = Marshal.ReadIntPtr(credentialsPointer, index * IntPtr.Size);
                    var credential = Marshal.PtrToStructure<NativeCredential>(credentialPointer);
                    var target = credential.TargetName;
                    if (target is not null && !CredDeleteW(target, GenericCredential, 0))
                    {
                        var error = Marshal.GetLastWin32Error();
                        if (error != ErrorNotFound) throw new Win32Exception(error);
                    }
                }
            }
            finally
            {
                CredFree(credentialsPointer);
            }

            return Task.CompletedTask;
        }

        private string GetTarget<T>(string key)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(key);
            var keyBytes = Encoding.UTF8.GetBytes($"{_clientId}:{typeof(T).AssemblyQualifiedName}:{key}");
            try
            {
                return TargetPrefix + Convert.ToHexString(SHA256.HashData(keyBytes));
            }
            finally
            {
                CryptographicOperations.ZeroMemory(keyBytes);
            }
        }

        private static void ZeroAndFree(IntPtr pointer, int length)
        {
            if (pointer == IntPtr.Zero) return;
            for (var index = 0; index < length; index++) Marshal.WriteByte(pointer, index, 0);
            Marshal.FreeHGlobal(pointer);
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct NativeCredential
        {
            public uint Flags;
            public uint Type;
            [MarshalAs(UnmanagedType.LPWStr)] public string? TargetName;
            [MarshalAs(UnmanagedType.LPWStr)] public string? Comment;
            public long LastWritten;
            public uint CredentialBlobSize;
            public IntPtr CredentialBlob;
            public uint Persist;
            public uint AttributeCount;
            public IntPtr Attributes;
            [MarshalAs(UnmanagedType.LPWStr)] public string? TargetAlias;
            [MarshalAs(UnmanagedType.LPWStr)] public string? UserName;
        }

        [DllImport("advapi32.dll", EntryPoint = "CredWriteW", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CredWriteW(ref NativeCredential credential, uint flags);

        [DllImport("advapi32.dll", EntryPoint = "CredReadW", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CredReadW(string targetName, uint type, uint flags, out IntPtr credential);

        [DllImport("advapi32.dll", EntryPoint = "CredDeleteW", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CredDeleteW(string targetName, uint type, uint flags);

        [DllImport("advapi32.dll", EntryPoint = "CredEnumerateW", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CredEnumerateW(string filter, uint flags, out uint count, out IntPtr credentials);

        [DllImport("advapi32.dll", EntryPoint = "CredFree")]
        private static extern void CredFree(IntPtr buffer);
    }
}

public sealed record DriveUploadFile(string FullPath, string RelativePath);
public sealed record DriveUploadProgress(int FilesUploaded, int TotalFiles, long BytesUploaded, long TotalBytes);
public sealed record DriveUploadResult(int FilesUploaded);
