using Microsoft.AspNetCore.Identity;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using tickets.Data;
using tickets.Models;
using tickets.Services;
using Xunit;

namespace tickets.Tests;

/// <summary>
/// Account edits must go through Identity so its normalized lookup columns stay
/// in sync. These run against a real SQLite database and a real UserManager, so
/// the lookups behave exactly as they do at login time.
/// </summary>
public class AccountFieldsTests : IDisposable
{
    private readonly SqliteConnection _conn;
    private readonly ServiceProvider _services;

    public AccountFieldsTests()
    {
        _conn = new SqliteConnection("DataSource=:memory:");
        _conn.Open();

        _services = new ServiceCollection()
            .AddLogging()
            .AddDbContext<AppDb>(o => o.UseSqlite(_conn))
            // Mirror the app's Identity options (see Program.cs) so these tests
            // exercise the same validation rules production does.
            .AddIdentityCore<AppUser>(o =>
            {
                o.User.RequireUniqueEmail = true;
                o.Password.RequiredLength = 6;
                o.Password.RequireDigit = true;
                o.Password.RequireUppercase = false;
                o.Password.RequireLowercase = false;
                o.Password.RequireNonAlphanumeric = false;
            })
            .AddEntityFrameworkStores<AppDb>()
            .Services
            .BuildServiceProvider();

        using var scope = _services.CreateScope();
        scope.ServiceProvider.GetRequiredService<AppDb>().Database.EnsureCreated();
    }

    public void Dispose()
    {
        _services.Dispose();
        _conn.Dispose();
    }

    private async Task<(UserManager<AppUser> Users, AppUser User)> NewUserAsync(
        string nickname = "tester", string email = "tester@example.com")
    {
        var users = _services.CreateScope().ServiceProvider.GetRequiredService<UserManager<AppUser>>();
        var user = new AppUser { UserName = nickname, Email = email, FirstName = "Test", LastName = "User" };
        var created = await users.CreateAsync(user, "Passw0rd1");
        Assert.True(created.Succeeded, string.Join("; ", created.Errors.Select(e => e.Description)));
        return (users, user);
    }

    [Fact]
    public async Task ChangingNickname_UpdatesTheLoginLookup()
    {
        var (users, user) = await NewUserAsync();

        var result = await AccountFields.ApplyAsync(
            users, user, "Test", "User", "tester@example.com", "renamed", null);

        Assert.True(result.Succeeded, string.Join("; ", result.Errors));

        // Login resolves users by normalized name — the new nickname must find
        // them and the old one must not, or the rename locks the user out.
        Assert.NotNull(await users.FindByNameAsync("renamed"));
        Assert.Null(await users.FindByNameAsync("tester"));
    }

    [Fact]
    public async Task ChangingEmail_UpdatesTheEmailLookup()
    {
        var (users, user) = await NewUserAsync();

        var result = await AccountFields.ApplyAsync(
            users, user, "Test", "User", "moved@example.com", "tester", null);

        Assert.True(result.Succeeded, string.Join("; ", result.Errors));
        Assert.NotNull(await users.FindByEmailAsync("moved@example.com"));
        Assert.Null(await users.FindByEmailAsync("tester@example.com"));
    }

    [Fact]
    public async Task TakingAnotherUsersNickname_IsRejected()
    {
        await NewUserAsync("taken", "taken@example.com");
        var (users, user) = await NewUserAsync("mine", "mine@example.com");

        var result = await AccountFields.ApplyAsync(
            users, user, "Test", "User", "mine@example.com", "taken", null);

        Assert.False(result.Succeeded);
        Assert.NotEmpty(result.Errors);
    }

    [Fact]
    public async Task TakingAnotherUsersEmail_IsRejected()
    {
        await NewUserAsync("other", "other@example.com");
        var (users, user) = await NewUserAsync("mine", "mine@example.com");

        var result = await AccountFields.ApplyAsync(
            users, user, "Test", "User", "other@example.com", "mine", null);

        Assert.False(result.Succeeded);
        Assert.NotEmpty(result.Errors);
    }

    [Fact]
    public async Task EditingOtherFieldsOnly_IsPersisted()
    {
        var (users, user) = await NewUserAsync();

        var result = await AccountFields.ApplyAsync(
            users, user, "Ada", "Lovelace", "tester@example.com", "tester", "+48123456789");

        Assert.True(result.Succeeded, string.Join("; ", result.Errors));

        var reloaded = await users.FindByNameAsync("tester");
        Assert.NotNull(reloaded);
        Assert.Equal("Ada", reloaded!.FirstName);
        Assert.Equal("Lovelace", reloaded.LastName);
        Assert.Equal("+48123456789", reloaded.PhoneNumber);
    }

    [Fact]
    public async Task BlankNickname_IsRejected()
    {
        var (users, user) = await NewUserAsync();

        var result = await AccountFields.ApplyAsync(
            users, user, "Test", "User", "tester@example.com", "   ", null);

        Assert.False(result.Succeeded);
    }
}
