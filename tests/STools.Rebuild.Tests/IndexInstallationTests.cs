using STools.Features.Search;
using Xunit;

namespace STools.Rebuild.Tests;

public class IndexInstallationTests
{
    [Fact]
    public void LockedRegistrationCannotRedirectAnExistingTask()
    {
        var root = Directory.CreateTempSubdirectory("STools.IndexLocked.");
        try
        {
            string registration = Path.Combine(root.FullName, "registration.txt");
            string staging = registration + ".tmp";
            string taskTarget = "old-worker";
            File.WriteAllText(registration, taskTarget);
            File.WriteAllText(staging, "new-worker");

            using (File.OpenRead(registration))
            {
                var error = Record.Exception(() => IndexAccess.CommitRegistrationWithRollback(
                    staging, registration, () => taskTarget = "new-worker", _ => { }));
                Assert.True(error is IOException or UnauthorizedAccessException, error?.ToString());
            }

            Assert.Equal("old-worker", taskTarget);
            Assert.Equal(taskTarget, File.ReadAllText(registration));
            Assert.Single(root.GetFiles());
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public void InstallRootLivesUnderProgramFilesSinEStools()
    {
        const string sid = "S-1-5-21-3623811015-3361044348-30300820-1013";
        string expected = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "SinE", "STools", "Index-" + sid);
        Assert.Equal(expected, IndexAccess.InstallRoot(sid));
    }

    [Fact]
    public void RemovalRequiresMatchingRegistrationAndInstallationPath()
    {
        const string client = @"C:\Applications\STools\STools.exe";
        string[] record = ["owner", client, "digest", "previous-contract"];
        Assert.True(IndexAccess.RegistrationBelongsTo(record, "owner", client.ToLowerInvariant()));
        Assert.False(IndexAccess.RegistrationBelongsTo(record, "another", client));
        Assert.False(IndexAccess.RegistrationBelongsTo(record, "owner", @"D:\Portable\STools.exe"));
        Assert.False(IndexAccess.RegistrationBelongsTo(record[..2], "owner", client));
    }

    [Fact]
    public void OnlyTheAccountSpecificScheduledWorkerMatchesCleanup()
    {
        const string root = @"C:\Example\Index-Owner";
        string image = "index-" + new string('f', 64) + ".exe";
        Assert.True(IndexAccess.IsIndexWorker(root, Path.Combine(root, image)));
        foreach (string other in new[]
        {
            Path.Combine(root, "subdir", image), Path.Combine(root + "-other", image),
            Path.Combine(root, "index-user.exe"), Path.Combine(root, image + ".tmp"),
            Path.Combine(root, "Workers", "STools.IndexWorker.exe")
        })
            Assert.False(IndexAccess.IsIndexWorker(root, other));
    }

    [Fact]
    public void FailedWorkerCopyDoesNotPublishPartialBytesAndAnUpgradeCanRepairThem()
    {
        var root = Directory.CreateTempSubdirectory("STools.IndexWorker.");
        try
        {
            string source = Path.Combine(root.FullName, "source.bin");
            File.WriteAllText(source, "complete file");
            string digest = IndexAccess.HashFile(source);
            string target = Path.Combine(root.FullName, "index-" + digest + ".exe");
            Assert.False(IndexAccess.StageWorker(source, target, new string('0', 64), _ => Assert.Fail()));
            Assert.False(File.Exists(target));
            File.WriteAllText(target, "interrupted");
            Assert.Throws<IOException>(() => IndexAccess.StageWorker(source, target, digest,
                _ => throw new IOException("ACL failure")));
            Assert.Equal("interrupted", File.ReadAllText(target));
            Assert.False(File.Exists(target + ".tmp"));
            Assert.True(IndexAccess.StageWorker(source, target, digest, path =>
            {
                Assert.NotEqual(target, path);
                Assert.Equal(digest, IndexAccess.HashFile(path));
            }));
            Assert.Equal(digest, IndexAccess.HashFile(target));
            Assert.True(IndexAccess.StageWorker(source, target, digest, path => Assert.Equal(target, path)));
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public void LockedWorkerKeepsRegistrationForRetryAndUnrelatedFilesSurvive()
    {
        var root = Directory.CreateTempSubdirectory("STools.IndexRemoval.");
        try
        {
            string worker = Path.Combine(root.FullName, $"index-{new string('a', 64)}.exe");
            string registration = Path.Combine(root.FullName, "registration.txt");
            string unrelated = Path.Combine(root.FullName, "index-user.exe");
            string oldRecord = registration + ".previous-" + Guid.NewGuid().ToString("N");
            foreach (var file in new[] { worker, registration, unrelated, worker + ".tmp", oldRecord })
                File.WriteAllText(file, "sample");
            using (File.OpenRead(worker))
                Assert.ThrowsAny<IOException>(() => IndexAccess.RemoveWorkerFiles(root.FullName));
            Assert.True(File.Exists(registration));
            IndexAccess.RemoveWorkerFiles(root.FullName);
            Assert.False(File.Exists(worker));
            Assert.False(File.Exists(registration));
            Assert.True(File.Exists(unrelated));
            Assert.Single(root.GetFiles());
        }
        finally { root.Delete(true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SchedulerFailureRestoresExactlyThePriorRegistration(bool upgrading)
    {
        var root = Directory.CreateTempSubdirectory("STools.IndexRollback.");
        try
        {
            string temporary = Path.Combine(root.FullName, "registration.txt.tmp");
            string destination = Path.Combine(root.FullName, "registration.txt");
            File.WriteAllText(temporary, "new-record");
            if (upgrading) File.WriteAllText(destination, "existing-record");
            bool registered = false;

            Assert.Throws<IOException>(() => IndexAccess.CommitRegistrationWithRollback(
                temporary,
                destination,
                registerTask: () =>
                {
                    Assert.Equal("new-record", File.ReadAllText(destination));
                    registered = true;
                    throw new IOException("simulated scheduler failure");
                },
                protectFile: path => Assert.Equal(temporary, path)));

            Assert.True(registered);
            if (upgrading) Assert.Equal("existing-record", File.ReadAllText(destination));
            Assert.Equal(upgrading ? 1 : 0, root.GetFiles().Length);
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public void ProtectionFailureLeavesTheExistingTaskAndRegistrationIntact()
    {
        var root = Directory.CreateTempSubdirectory("STools.IndexUpgradeRollback.");
        try
        {
            string temporary = Path.Combine(root.FullName, "registration.txt.tmp");
            string destination = Path.Combine(root.FullName, "registration.txt");
            File.WriteAllText(destination, "existing-record");
            File.WriteAllText(temporary, "new-record");
            int registered = 0;

            Assert.Throws<IOException>(() => IndexAccess.CommitRegistrationWithRollback(
                temporary,
                destination,
                registerTask: () => registered++,
                protectFile: _ => throw new IOException("simulated ACL failure")));

            Assert.Equal(0, registered);
            Assert.False(File.Exists(temporary));
            Assert.Equal("existing-record", File.ReadAllText(destination));
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public void BlockedRollbackRetainsThePreviousRecordAndBothFailures()
    {
        var root = Directory.CreateTempSubdirectory("STools.IndexRollback.");
        FileStream? held = null;
        try
        {
            string destination = Path.Combine(root.FullName, "registration.txt");
            string staging = destination + ".tmp";
            File.WriteAllText(destination, "previous");
            File.WriteAllText(staging, "current");
            var error = Assert.Throws<IOException>(() => IndexAccess.CommitRegistrationWithRollback(
                staging, destination, () =>
                {
                    held = File.OpenRead(destination);
                    throw new InvalidOperationException("scheduler unavailable");
                }, _ => { }));

            Assert.Equal(2, Assert.IsType<AggregateException>(error.InnerException).InnerExceptions.Count);
            string backup = Assert.Single(root.GetFiles("registration.txt.previous-*")).FullName;
            Assert.Contains(backup, error.Message);
            Assert.Equal("previous", File.ReadAllText(backup));
        }
        finally { held?.Dispose(); root.Delete(true); }
    }

    [Fact]
    public void SuccessfulUpgradePublishesProtectedRecordAndDiscardsBackup()
    {
        var root = Directory.CreateTempSubdirectory("STools.IndexUpgrade.");
        try
        {
            string destination = Path.Combine(root.FullName, "registration.txt");
            string staging = destination + ".tmp";
            File.WriteAllText(destination, "old-worker");
            File.WriteAllText(staging, "new-worker");
            string? protectedText = null, taskTarget = null;
            IndexAccess.CommitRegistrationWithRollback(staging, destination,
                () => { taskTarget = File.ReadAllText(destination); Assert.Equal(protectedText, taskTarget); },
                path => protectedText = File.ReadAllText(path));
            Assert.Equal("new-worker", taskTarget);
            Assert.Single(root.GetFiles());
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public void ConcurrentSetupsOfTheSameAccountCannotInterleave()
    {
        var root = Directory.CreateTempSubdirectory("STools.IndexLease.");
        try
        {
            string target = Path.Combine(root.FullName, "first");
            using (IndexAccess.AcquireSetupLease(target))
            {
                Assert.ThrowsAny<IOException>(() => IndexAccess.AcquireSetupLease(target));
                using var other = IndexAccess.AcquireSetupLease(Path.Combine(root.FullName, "second"));
            }
            using (IndexAccess.AcquireSetupLease(target)) { }
            Assert.Empty(root.GetFiles());
        }
        finally { root.Delete(true); }
    }
}
