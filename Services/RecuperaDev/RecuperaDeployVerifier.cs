using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace SendDoc.Api.Services.RecuperaDev;

public sealed record RecuperaDeployStatusDto(
    bool CanCompare,
    bool InSync,
    string? LocalVersion,
    string? RemoteVersion,
    int? ExpectedRevision,
    string? LocalHash,
    string? RemoteHash,
    DateTime? LocalModifiedUtc,
    DateTime? RemoteModifiedUtc,
    string LocalDir,
    string RemoteDir,
    string Message);

public sealed record RecuperaDeploySyncResultDto(
    bool Ok,
    bool WasInSync,
    bool DeployQueued,
    RecuperaDeployStatusDto Status);

internal static class RecuperaDeployVerifier
{
    private const string ApplicationManifest = "Recupera.application";
    private static readonly string[] KeyFiles = { "setup.exe", ApplicationManifest, "Recupera.exe" };
    private static readonly Regex VersionRegex = new(
        @"version=""(\d+\.\d+\.\d+\.\d+)""",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public static RecuperaDeployStatusDto Compare(
        string localDir,
        string remoteDir,
        int? expectedRevision = null)
    {
        localDir = Path.GetFullPath(localDir.Trim());
        remoteDir = remoteDir.Trim();

        var localFile = Path.Combine(localDir, ApplicationManifest);
        var remoteFile = remoteDir.StartsWith(@"\\", StringComparison.Ordinal)
            ? Path.Combine(remoteDir, ApplicationManifest)
            : Path.Combine(Path.GetFullPath(remoteDir), ApplicationManifest);

        if (!Directory.Exists(localDir))
        {
            return new RecuperaDeployStatusDto(
                CanCompare: false,
                InSync: false,
                LocalVersion: null,
                RemoteVersion: null,
                ExpectedRevision: expectedRevision,
                LocalHash: null,
                RemoteHash: null,
                LocalModifiedUtc: null,
                RemoteModifiedUtc: null,
                LocalDir: localDir,
                RemoteDir: remoteDir,
                Message: $"Deploy local nao encontrado: {localDir}");
        }

        if (!File.Exists(localFile))
        {
            return new RecuperaDeployStatusDto(
                CanCompare: false,
                InSync: false,
                LocalVersion: null,
                RemoteVersion: null,
                ExpectedRevision: expectedRevision,
                LocalHash: null,
                RemoteHash: null,
                LocalModifiedUtc: null,
                RemoteModifiedUtc: null,
                LocalDir: localDir,
                RemoteDir: remoteDir,
                Message: $"Manifesto local ausente: {localFile}");
        }

        if (!File.Exists(remoteFile))
        {
            var localOnly = ReadFileInfo(localFile);
            return new RecuperaDeployStatusDto(
                CanCompare: true,
                InSync: false,
                LocalVersion: localOnly.Version,
                RemoteVersion: null,
                ExpectedRevision: expectedRevision,
                LocalHash: localOnly.HashPrefix,
                RemoteHash: null,
                LocalModifiedUtc: localOnly.ModifiedUtc,
                RemoteModifiedUtc: null,
                LocalDir: localDir,
                RemoteDir: remoteDir,
                Message: "Recupera.application nao encontrado no servidor 115.");
        }

        var local = ReadFileInfo(localFile);
        var remote = ReadFileInfo(remoteFile);
        var setupLocal = ReadOptionalFileInfo(localDir, "setup.exe");
        var setupRemote = ReadOptionalFileInfo(remoteDir, "setup.exe");
        var hashMatch = string.Equals(local.FullHash, remote.FullHash, StringComparison.OrdinalIgnoreCase);
        var setupHashMatch = setupLocal is null || setupRemote is null
            || string.Equals(setupLocal.FullHash, setupRemote.FullHash, StringComparison.OrdinalIgnoreCase);
        var versionMatch = string.IsNullOrWhiteSpace(local.Version)
            || string.IsNullOrWhiteSpace(remote.Version)
            || string.Equals(local.Version, remote.Version, StringComparison.OrdinalIgnoreCase);
        var revisionMatch = !expectedRevision.HasValue
            || string.Equals(remote.Version, $"1.0.0.{expectedRevision.Value}", StringComparison.OrdinalIgnoreCase);

        var inSync = hashMatch && setupHashMatch && versionMatch && revisionMatch;
        var message = inSync
            ? "Servidor 115 sincronizado com o deploy local (setup.exe + manifest)."
            : BuildOutOfSyncMessage(local, remote, expectedRevision, hashMatch && setupHashMatch, revisionMatch, setupLocal, setupRemote);

        return new RecuperaDeployStatusDto(
            CanCompare: true,
            InSync: inSync,
            LocalVersion: local.Version,
            RemoteVersion: remote.Version,
            ExpectedRevision: expectedRevision,
            LocalHash: local.HashPrefix,
            RemoteHash: remote.HashPrefix,
            LocalModifiedUtc: local.ModifiedUtc,
            RemoteModifiedUtc: remote.ModifiedUtc,
            LocalDir: localDir,
            RemoteDir: remoteDir,
            Message: message);
    }

    private static string BuildOutOfSyncMessage(
        FileInfoSnapshot local,
        FileInfoSnapshot remote,
        int? expectedRevision,
        bool hashMatch,
        bool revisionMatch,
        FileInfoSnapshot? setupLocal,
        FileInfoSnapshot? setupRemote)
    {
        if (setupLocal is not null && setupRemote is not null
            && !string.Equals(setupLocal.FullHash, setupRemote.FullHash, StringComparison.OrdinalIgnoreCase))
        {
            return $"setup.exe desatualizado no 115 (local {setupLocal.ModifiedUtc:dd/MM HH:mm}, remoto {setupRemote.ModifiedUtc:dd/MM HH:mm}).";
        }

        if (!hashMatch)
        {
            return $"115 desatualizado: hash local {local.HashPrefix} ≠ remoto {remote.HashPrefix}.";
        }

        if (!revisionMatch && expectedRevision.HasValue)
        {
            return $"115 na versao {remote.Version ?? "?"}; esperado 1.0.0.{expectedRevision.Value}.";
        }

        return $"115 desatualizado: local {local.Version ?? "?"} vs remoto {remote.Version ?? "?"}." ;
    }

    private sealed record FileInfoSnapshot(
        string? Version,
        string HashPrefix,
        string FullHash,
        DateTime ModifiedUtc);

    private static FileInfoSnapshot ReadFileInfo(string path)
    {
        var info = new FileInfo(path);
        var hash = ComputeSha256(path);
        return new FileInfoSnapshot(
            ParseClickOnceVersion(path),
            hash[..Math.Min(16, hash.Length)],
            hash,
            info.LastWriteTimeUtc);
    }

    private static FileInfoSnapshot? ReadOptionalFileInfo(string dir, string fileName)
    {
        var path = Path.Combine(dir, fileName);
        return File.Exists(path) ? ReadFileInfo(path) : null;
    }

    private static string ComputeSha256(string path)
    {
        using var stream = File.OpenRead(path);
        var bytes = SHA256.HashData(stream);
        return Convert.ToHexString(bytes);
    }

    private static string? ParseClickOnceVersion(string manifestPath)
    {
        try
        {
            var text = File.ReadAllText(manifestPath);
            var match = VersionRegex.Match(text);
            if (match.Success)
                return match.Groups[1].Value;

            var doc = XDocument.Parse(text);
            var identity = doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "assemblyIdentity");
            return identity?.Attribute("version")?.Value;
        }
        catch
        {
            return null;
        }
    }
}
