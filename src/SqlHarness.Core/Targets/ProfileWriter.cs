using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Text.Json;

using SqlHarness.Core.Auth;
using SqlHarness.Core.Mutations;

namespace SqlHarness.Core.Targets;

public enum ProfileWriteStatus { Success, Invalid, Conflict, NotFound, IoError, SecurityMetadata }
public sealed record ProfileFieldError(string Field, string Message);
public sealed record ProfileWriteResult(ProfileWriteStatus Status, string? Revision = null, IReadOnlyDictionary<string, TargetProfile>? Profiles = null, ProfileFieldError? Error = null)
{
    /// <summary>The saved document, set on success.</summary>
    public TargetsDocument? Document { get; init; }
}

/// <summary>
/// Replaces one entry of <c>targets</c> in targets.json and leaves every other byte alone. Connections
/// and environments are edited by hand, because one of them can change many targets at once.
/// </summary>
public static class ProfileWriter
{
    public static bool EditingSupported => OperatingSystem.IsWindows();
    public const string EditingUnavailableReason = "Target editing is available only on Windows.";
    private static readonly object Gate = new();
    public static string Revision(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    public static ProfileWriteResult Update(string path, string address, string expectedRevision, TargetDefinition target, CancellationToken cancellationToken = default)
        => UpdateCore(path, address, expectedRevision, target, cancellationToken, null, EditingSupported);

    internal static ProfileWriteResult UpdateWithTestHook(string path, string address, string expectedRevision, TargetDefinition target, Action onTempCreated, CancellationToken cancellationToken = default, bool? editingSupported = null)
        => UpdateCore(path, address, expectedRevision, target, cancellationToken, onTempCreated, editingSupported ?? EditingSupported);

    private static ProfileWriteResult UpdateCore(string path, string address, string expectedRevision, TargetDefinition target, CancellationToken cancellationToken, Action? onTempCreated, bool editingSupported)
    {
        if (!editingSupported) return new(ProfileWriteStatus.SecurityMetadata);
        lock (Gate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string? temp = null;
            try
            {
                byte[] original;
                try { original = File.ReadAllBytes(path); }
                catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return new(ProfileWriteStatus.Invalid); }
                TargetsDocument document;
                try
                {
                    document = TargetsDocument.Parse(original);
                    document.Compile();
                }
                catch (Exception e) when (e is JsonException or NotSupportedException) { return new(ProfileWriteStatus.Invalid); }
                if (Revision(original) != expectedRevision) return new(ProfileWriteStatus.Conflict);
                if (document.Targets?.ContainsKey(address) != true) return new(ProfileWriteStatus.NotFound);
                if (Validate(document, address, target) is { } invalid) return new(ProfileWriteStatus.Invalid, Error: invalid);
                if (FindTarget(original, address) is not { } span) return new(ProfileWriteStatus.NotFound);

                var replacement = JsonSerializer.SerializeToUtf8Bytes(target, TargetsDocument.Options);
                byte[] candidate = [.. original.AsSpan(0, span.Start), .. replacement, .. original.AsSpan(span.End)];
                TargetsDocument savedDocument;
                IReadOnlyDictionary<string, TargetProfile> saved;
                try
                {
                    savedDocument = TargetsDocument.Parse(candidate);
                    saved = savedDocument.Compile();
                }
                catch (Exception e) when (e is JsonException or NotSupportedException) { return new(ProfileWriteStatus.Invalid); }
                temp = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path))!, $".sqlharness-{Guid.NewGuid():N}.tmp");
                using (var stream = CreateProtectedTemp(path, temp)) { onTempCreated?.Invoke(); stream.Write(candidate); stream.Flush(true); }
                if (Revision(File.ReadAllBytes(path)) != expectedRevision) return new(ProfileWriteStatus.Conflict);
                cancellationToken.ThrowIfCancellationRequested();
                File.Replace(temp, path, null);
                temp = null;
                return new(ProfileWriteStatus.Success, Revision(candidate), saved) { Document = savedDocument };
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return new(ProfileWriteStatus.IoError); }
            finally { if (temp is not null) { try { File.Delete(temp); } catch (IOException) { } catch (UnauthorizedAccessException) { } } }
        }
    }

    /// <summary>Byte range of the entry's value inside the root <c>targets</c> object.</summary>
    private static (int Start, int End)? FindTarget(byte[] json, string address)
    {
        var reader = new Utf8JsonReader(json);
        reader.Read();
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            var isTargets = string.Equals(reader.GetString(), "targets", StringComparison.OrdinalIgnoreCase);
            reader.Read();
            if (!isTargets)
            {
                reader.Skip();
                continue;
            }
            while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
            {
                var found = reader.GetString() == address;
                reader.Read();
                var start = (int)reader.TokenStartIndex;
                reader.Skip();
                if (found) return (start, (int)reader.BytesConsumed);
            }
        }
        return null;
    }

    internal static FileStream CreateProtectedTemp(string path, string temp)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        var security = new FileInfo(path).GetAccessControl(AccessControlSections.Access);
        return new FileInfo(temp).Create(FileMode.CreateNew, FileSystemRights.Write, FileShare.None, 4096, FileOptions.None, security);
    }

    internal static ProfileFieldError? Validate(TargetsDocument document, string address, TargetDefinition? target)
    {
        if (target is null) return new("profile", "A target entry is required.");
        TargetProfile profile;
        try { profile = document.CompileTarget(address, target); }
        catch (TargetsFormatException e) { return new(e.Field, e.Message); }
        return ConnectionError(profile);
    }

    /// <summary>Authentication is checked when a target is used, so one bad connection does not disable the whole file.</summary>
    private static ProfileFieldError? ConnectionError(TargetProfile profile)
    {
        try
        {
            var auth = AuthSpec.Parse(profile.Auth, profile.SqlUser, profile.PasswordEnvVar, profile.TrustServerCertificate);
            return profile.Platform == TargetPlatform.Postgres && auth.Strategy != AuthStrategy.Sql
                ? new("connection", "Postgres requires SQL authentication.")
                : null;
        }
        catch (SqlHarnessSafetyException) { return new("connection", "The connection has invalid authentication settings."); }
    }
}