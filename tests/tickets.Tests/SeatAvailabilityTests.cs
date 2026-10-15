using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using tickets.Data;
using tickets.Models;
using tickets.Services;
using Xunit;

namespace tickets.Tests;

/// <summary>
/// The rule every booking path shares: a seat is unavailable if anyone has
/// reserved it, or if somebody else is holding it mid-checkout.
/// </summary>
public class SeatAvailabilityTests : IDisposable
{
    private const string Me = "user-me";
    private const string Other = "user-other";

    private readonly SqliteConnection _conn;
    private readonly AppDb _db;
    private readonly int _screeningId;

    public SeatAvailabilityTests()
    {
        _conn = new SqliteConnection("DataSource=:memory:");
        _conn.Open();
        _db = new AppDb(new DbContextOptionsBuilder<AppDb>().UseSqlite(_conn).Options);
        _db.Database.EnsureCreated();

        foreach (var id in new[] { Me, Other })
            _db.Users.Add(new AppUser { Id = id, UserName = id, Email = $"{id}@example.com", FirstName = "A", LastName = "B" });

        var screening = new Screening { FilmTitle = "Test Film", StartTime = DateTime.Now.AddDays(1), CinemaId = 1 };
        _db.Screenings.Add(screening);
        _db.SaveChanges();
        _screeningId = screening.Id;
    }

    public void Dispose()
    {
        _db.Dispose();
        _conn.Dispose();
    }

    private void Hold(int seatId, string userId, TimeSpan expiresIn)
    {
        _db.SeatHolds.Add(new SeatHold
        {
            ScreeningId = _screeningId,
            SeatId = seatId,
            AppUserId = userId,
            ExpiresAt = DateTime.UtcNow.Add(expiresIn)
        });
        _db.SaveChanges();
    }

    private Task<HashSet<int>> UnavailableFor(string? userId) =>
        SeatAvailability.UnavailableSeatIdsAsync(_db, _screeningId, userId, DateTime.UtcNow);

    [Fact]
    public async Task ReservedSeat_IsUnavailableToEveryone()
    {
        _db.Reservations.Add(new Reservation { ScreeningId = _screeningId, SeatId = 1, AppUserId = Other });
        await _db.SaveChangesAsync();

        Assert.Contains(1, await UnavailableFor(Me));
        Assert.Contains(1, await UnavailableFor(Other));
        Assert.Contains(1, await UnavailableFor(null));
    }

    [Fact]
    public async Task SeatHeldByAnotherUser_IsUnavailableToMe()
    {
        Hold(seatId: 2, userId: Other, expiresIn: TimeSpan.FromMinutes(5));

        Assert.Contains(2, await UnavailableFor(Me));
    }

    [Fact]
    public async Task SeatHeldByMe_IsStillAvailableToMe()
    {
        Hold(seatId: 3, userId: Me, expiresIn: TimeSpan.FromMinutes(5));

        // I must be able to finish checking out on the seat I'm holding...
        Assert.DoesNotContain(3, await UnavailableFor(Me));
        // ...while it stays blocked for everyone else.
        Assert.Contains(3, await UnavailableFor(Other));
    }

    [Fact]
    public async Task ExpiredHold_DoesNotBlockAnyone()
    {
        Hold(seatId: 4, userId: Other, expiresIn: TimeSpan.FromMinutes(-1));

        Assert.DoesNotContain(4, await UnavailableFor(Me));
    }

    [Fact]
    public async Task AnonymousVisitor_SeesActiveHoldsAsTaken()
    {
        Hold(seatId: 5, userId: Other, expiresIn: TimeSpan.FromMinutes(5));

        Assert.Contains(5, await UnavailableFor(null));
    }

    [Fact]
    public async Task FreeSeat_IsAvailable()
    {
        Assert.Empty(await UnavailableFor(Me));
    }
}
