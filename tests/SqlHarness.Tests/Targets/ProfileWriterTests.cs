using System.Security.AccessControl;

using SqlHarness.Core.Targets;

namespace SqlHarness.Tests.Targets;

public sealed class ProfileWriterTests
{
    private const string Original = """
        {
          "connections": { "main": { "platform": "sqlserver", "server": "s", "auth": "integrated" }, "pg": { "platform": "postgres", "server": "s", "auth": "integrated" } },
          "environments": { "dev": { "protection": "open" } },
          "targets": { "dev/a": { "connection": "main", "database": "old" },   "dev/b": { "connection": "main",  "database": "sibling" } }
        }
        """;

    private static readonly TargetDefinition Edited = new("main", "new");

    [WindowsFact]
    public void Update_replaces_only_the_entry_and_rejects_a_stale_revision()
    {
        using var file = new TargetsFile(Original);
        var revision = ProfileWriter.Revision(file.Bytes);

        var saved = ProfileWriter.Update(file.Path, "dev/a", revision, Edited);

        Assert.Equal(ProfileWriteStatus.Success, saved.Status);
        Assert.Equal(Original.Replace("""{ "connection": "main", "database": "old" }""", """{"connection":"main","database":"new"}""", StringComparison.Ordinal), File.ReadAllText(file.Path));
        Assert.Equal("new", ProfileStore.Load(file.Path)["dev/a"].Database);
        Assert.Equal("new", saved.Profiles!["dev/a"].Database);
        Assert.Equal("new", saved.Document!.Targets!["dev/a"].Database);
        Assert.Equal(saved.Revision, ProfileWriter.Revision(file.Bytes));
        Assert.Equal(ProfileWriteStatus.Conflict, ProfileWriter.Update(file.Path, "dev/a", revision, Edited).Status);
    }

    [WindowsTheory]
    [InlineData("{broken")]
    [InlineData("""{ "dev/a": { "server": "s", "database": "d", "auth": "integrated", "vars": {} } }""")]
    [InlineData("""{ "connections": {}, "environments": {}, "targets": {}, "unknown": 1 }""")]
    [InlineData("""{ "connections": {}, "connections": {}, "environments": {}, "targets": {} }""")]
    [InlineData("""{ "connections": { "main": { "platform": "sqlserver", "server": "s", "auth": "integrated" } }, "environments": { "dev": { "protection": "open" } }, "targets": { "dev/a": { "connection": "main", "database": "d" }, "dev/b": { "connection": "missing", "database": "d" } } }""")]
    public void An_invalid_file_cannot_be_repaired_by_a_save(string source)
    {
        using var file = new TargetsFile(source);
        var before = file.Bytes;

        Assert.Equal(ProfileWriteStatus.Invalid, ProfileWriter.Update(file.Path, "dev/a", ProfileWriter.Revision(before), Edited).Status);
        Assert.Equal(before, file.Bytes);
    }

    [WindowsFact]
    public void Missing_file_and_missing_target_are_reported()
    {
        using var file = new TargetsFile(Original);
        var before = file.Bytes;

        Assert.Equal(ProfileWriteStatus.NotFound, ProfileWriter.Update(file.Path, "dev/c", ProfileWriter.Revision(before), Edited).Status);
        Assert.Equal(before, file.Bytes);
        File.Delete(file.Path);
        Assert.Equal(ProfileWriteStatus.Invalid, ProfileWriter.Update(file.Path, "dev/a", "revision", Edited).Status);
    }

    [WindowsTheory]
    [InlineData("missing", "d", null, "connection")]
    [InlineData("pg", "d", null, "connection")]
    [InlineData("main", "", null, "database")]
    [InlineData("main", "d_{missing}", null, "database")]
    [InlineData("main", "d", "operator", "policy")]
    public void An_invalid_entry_reports_its_field_and_writes_nothing(string connection, string database, string? mode, string field)
    {
        using var file = new TargetsFile(Original);
        var before = file.Bytes;

        var result = ProfileWriter.Update(file.Path, "dev/a", ProfileWriter.Revision(before),
            new TargetDefinition(connection, database, Policy: mode is null ? null : new TargetPolicy(new ProfileMutations(mode))));

        Assert.Equal(ProfileWriteStatus.Invalid, result.Status);
        Assert.Equal(field, result.Error?.Field);
        Assert.Equal(before, file.Bytes);
    }

    [WindowsFact]
    public void Extra_variables_are_reported_on_vars()
    {
        using var file = new TargetsFile(Original);

        var result = ProfileWriter.Update(file.Path, "dev/a", ProfileWriter.Revision(file.Bytes),
            new TargetDefinition("main", "d", new Dictionary<string, string> { ["v"] = "x" }));

        Assert.Equal("vars", result.Error?.Field);
    }

    [WindowsFact]
    public void Cancellation_before_and_after_temp_creation_keeps_the_original()
    {
        using var file = new TargetsFile(Original);
        var before = file.Bytes;
        using var early = new CancellationTokenSource();
        early.Cancel();
        using var late = new CancellationTokenSource();

        Assert.Throws<OperationCanceledException>(() => ProfileWriter.Update(file.Path, "dev/a", ProfileWriter.Revision(before), Edited, early.Token));
        Assert.Throws<OperationCanceledException>(() => ProfileWriter.UpdateWithTestHook(file.Path, "dev/a", ProfileWriter.Revision(before), Edited, late.Cancel, late.Token));
        file.AssertUntouched(before);
    }

    [WindowsFact]
    public void Io_failures_keep_the_original_and_clean_up()
    {
        using var file = new TargetsFile(Original);
        var before = file.Bytes;

        Assert.Equal(ProfileWriteStatus.IoError, ProfileWriter.UpdateWithTestHook(
            file.Path, "dev/a", ProfileWriter.Revision(before), Edited, () => throw new IOException("private marker")).Status);
        using (new FileStream(file.Path, FileMode.Open, FileAccess.Read, FileShare.Read))
            Assert.Equal(ProfileWriteStatus.IoError, ProfileWriter.Update(file.Path, "dev/a", ProfileWriter.Revision(before), Edited).Status);
        file.AssertUntouched(before);
    }

    [Fact]
    public void Save_preserves_restricted_file_permissions()
    {
        using var file = new TargetsFile(Original);
        if (OperatingSystem.IsWindows())
        {
            var info = new FileInfo(file.Path);
            var security = info.GetAccessControl();
            security.SetAccessRuleProtection(true, false);
            var identity = System.Security.Principal.WindowsIdentity.GetCurrent().User!;
            security.AddAccessRule(new FileSystemAccessRule(identity, FileSystemRights.FullControl, AccessControlType.Allow));
            info.SetAccessControl(security);
            var original = info.GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.Access);
            Assert.Equal(ProfileWriteStatus.Success, ProfileWriter.Update(file.Path, "dev/a", ProfileWriter.Revision(file.Bytes), Edited).Status);
            Assert.Equal(original, info.GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.Access));
        }
        else
        {
            File.SetUnixFileMode(file.Path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            Assert.Equal(ProfileWriteStatus.SecurityMetadata, ProfileWriter.Update(file.Path, "dev/a", ProfileWriter.Revision(file.Bytes), Edited).Status);
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(file.Path));
        }
    }

    [Fact]
    public void Unsupported_platform_refuses_before_access_or_temp_creation()
    {
        using var file = new TargetsFile(Original);
        var before = file.Bytes;
        var called = false;

        var result = ProfileWriter.UpdateWithTestHook(file.Path, "dev/a", ProfileWriter.Revision(before), Edited, () => called = true, editingSupported: false);

        Assert.Equal(ProfileWriteStatus.SecurityMetadata, result.Status);
        Assert.False(called);
        file.AssertUntouched(before);
    }

    private sealed class TargetsFile : IDisposable
    {
        private readonly string _directory = Directory.CreateTempSubdirectory("sqlharness-writer-").FullName;

        internal TargetsFile(string content) => File.WriteAllText(Path, content);

        internal string Path => System.IO.Path.Combine(_directory, "targets.json");
        internal byte[] Bytes => File.ReadAllBytes(Path);

        internal void AssertUntouched(byte[] before)
        {
            Assert.Equal(before, Bytes);
            Assert.Single(Directory.GetFiles(_directory));
        }

        public void Dispose() => Directory.Delete(_directory, true);
    }
}