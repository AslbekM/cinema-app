using Microsoft.EntityFrameworkCore;
using tickets.Data;

namespace tickets.Services
{
    /// <summary>Works out which seats a given user may still take for a screening.</summary>
    public static class SeatAvailability
    {
        /// <summary>
        /// Seats the user cannot take: already reserved by anyone, or under an
        /// unexpired checkout hold belonging to somebody else. The user's own
        /// holds are available to them — that's the point of holding a seat.
        /// </summary>
        public static async Task<HashSet<int>> UnavailableSeatIdsAsync(
            AppDb db, int screeningId, string? userId, DateTime nowUtc)
        {
            var reserved = await db.Reservations
                .Where(r => r.ScreeningId == screeningId)
                .Select(r => r.SeatId)
                .ToListAsync();

            var heldByOthers = await db.SeatHolds
                .Where(h => h.ScreeningId == screeningId && h.ExpiresAt > nowUtc && h.AppUserId != userId)
                .Select(h => h.SeatId)
                .ToListAsync();

            return reserved.Concat(heldByOthers).ToHashSet();
        }
    }
}
