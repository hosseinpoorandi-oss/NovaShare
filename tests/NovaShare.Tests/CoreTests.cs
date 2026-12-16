using NovaShare.Core.Data;
using NovaShare.Core.Models;
using NovaShare.Core.Security;
using NovaShare.Core.Services;
using Xunit;

namespace NovaShare.Tests;

public class CoreTests
{
    [Fact]
    public void PasswordHash_VerifiesCorrectPasswordOnly()
    {
        var h = PasswordHasher.Hash("S3cret-pass");
        Assert.True(PasswordHasher.Verify("S3cret-pass", h));
        Assert.False(PasswordHasher.Verify("wrong", h));
        Assert.NotEqual(h, PasswordHasher.Hash("S3cret-pass")); // random salt
    }

    [Fact]
    public void ByteSize_FormatsUnits() => Assert.Equal("1.5 KB", ByteSize.Format(1536));

    [Fact]
    public void FileNaming_AvoidsOverwrite()
    {
        var dir = Directory.CreateTempSubdirectory().FullName;
        File.WriteAllText(Path.Combine(dir, "a.txt"), "x");
        Assert.EndsWith("a (1).txt", FileNaming.Unique(dir, "a.txt"));
        Assert.Equal("evil.txt", Path.GetFileName(FileNaming.Unique(dir, @"..\..\evil.txt")));
    }

    [Fact]
    public void FirstRunAdmin_ThenOnlyAdminCreatesUsers()
    {
        var db = new Database(Path.Combine(Directory.CreateTempSubdirectory().FullName, "t.db"));
        db.Initialize();
        var session = new SessionContext();
        var users = new UserRepository(db);
        var settings = new SettingsService(new SettingsRepository(db));
        var auth = new AuthService(users, session, new ActivityLog(new ActivityRepository(db), session), settings);

        Assert.True(auth.NeedsSetup);
        auth.CreateInitialAdmin("admin", "password123");
        Assert.False(auth.NeedsSetup);
        Assert.Throws<UnauthorizedAccessException>(() => auth.CreateInitialAdmin("evil", "password123"));
        Assert.Throws<UnauthorizedAccessException>(() => auth.CreateUser(new User { Username = "bob" }, "password123")); // not signed in

        auth.Login("admin", "password123");
        auth.CreateUser(new User { Username = "bob" }, "password123");
        auth.Logout();
        auth.Login("bob", "password123");
        Assert.False(session.Can(Permission.Delete));
        Assert.Throws<UnauthorizedAccessException>(() => auth.ListUsers());
        Assert.Throws<NovaException>(() => auth.Login("bob", "nope"));

        // network sign-in is answered only by the administrator's PC
        Assert.True(auth.HandleRemoteLogin("bob", "password123").Ok);
        Assert.False(auth.HandleRemoteLogin("bob", "wrong").Ok);
        settings.IsHost = false;
        Assert.Equal("Err_NotHost", auth.HandleRemoteLogin("bob", "password123").Error);
    }
}
