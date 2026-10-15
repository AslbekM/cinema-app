using Microsoft.AspNetCore.Identity;
using tickets.Models;

namespace tickets.Services
{
    /// <summary>Outcome of applying account-field edits to a user.</summary>
    public sealed record AccountUpdateResult(bool Succeeded, bool IsConcurrencyConflict, string[] Errors)
    {
        public static AccountUpdateResult Ok() => new(true, false, Array.Empty<string>());
        public static AccountUpdateResult Failed(string[] errors) => new(false, false, errors);
        public static AccountUpdateResult Conflict(string message) => new(false, true, new[] { message });
    }

    /// <summary>
    /// Applies the editable account fields (name, contact details, nickname) to a user.
    /// </summary>
    public static class AccountFields
    {
        /// <summary>
        /// Nickname and email are changed through <see cref="UserManager{TUser}"/> rather than
        /// by assigning the properties directly: Identity looks users up by
        /// NormalizedUserName / NormalizedEmail, so a direct assignment saves the new
        /// display name but leaves the lookup columns stale — the user then can't log in
        /// with their new nickname. Going through the manager also runs Identity's
        /// validators, so duplicate nicknames and emails are rejected instead of saved.
        /// </summary>
        public static async Task<AccountUpdateResult> ApplyAsync(
            UserManager<AppUser> userManager,
            AppUser user,
            string firstName,
            string lastName,
            string email,
            string nickname,
            string? phoneNumber)
        {
            if (string.IsNullOrWhiteSpace(nickname))
                return AccountUpdateResult.Failed(new[] { "Nickname is required." });
            if (string.IsNullOrWhiteSpace(email))
                return AccountUpdateResult.Failed(new[] { "Email is required." });

            user.FirstName = firstName;
            user.LastName = lastName;
            user.PhoneNumber = phoneNumber;

            // SetUserNameAsync / SetEmailAsync each persist the user, so a plain
            // UpdateAsync only runs when neither of them did.
            var saved = false;

            if (!string.Equals(user.UserName, nickname, StringComparison.Ordinal))
            {
                var result = await userManager.SetUserNameAsync(user, nickname);
                if (!result.Succeeded) return Translate(result);
                saved = true;
            }

            if (!string.Equals(user.Email, email, StringComparison.Ordinal))
            {
                var result = await userManager.SetEmailAsync(user, email);
                if (!result.Succeeded) return Translate(result);
                saved = true;
            }

            if (!saved)
            {
                var result = await userManager.UpdateAsync(user);
                if (!result.Succeeded) return Translate(result);
            }

            return AccountUpdateResult.Ok();
        }

        /// <summary>
        /// Identity's store turns a failed concurrency token check into a
        /// ConcurrencyFailure result instead of throwing, so surface that
        /// separately — callers report it as a 409, not a validation error.
        /// </summary>
        private static AccountUpdateResult Translate(IdentityResult result)
        {
            if (result.Errors.Any(e => e.Code == nameof(IdentityErrorDescriber.ConcurrencyFailure)))
                return AccountUpdateResult.Conflict(
                    "This profile was changed by another session. Please reload and try again.");

            return AccountUpdateResult.Failed(result.Errors.Select(e => e.Description).ToArray());
        }
    }
}
