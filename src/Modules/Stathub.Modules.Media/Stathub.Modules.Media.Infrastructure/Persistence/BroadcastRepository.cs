using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Stathub.Modules.Media.Application;
using Stathub.Shared.Exceptions;

namespace Stathub.Modules.Media.Infrastructure.Persistence;

internal sealed class BroadcastRepository(MediaDbContext db, IDataProtectionProvider protection) : IBroadcastRepository
{
    private IDataProtector Protector(Guid tournamentId, Guid matchId) =>
        protection.CreateProtector("Stathub.Media.BroadcastKey.v1", tournamentId.ToString("N"), matchId.ToString("N"));

    public Task<HashSet<Guid>> ListConfiguredAsync(Guid tournamentId, Guid[] matchIds, CancellationToken ct) =>
        db.BroadcastKeys.Where(k => k.TournamentId == tournamentId && matchIds.Contains(k.MatchId))
            .Select(k => k.MatchId).ToHashSetAsync(ct);

    public async Task<string?> GetKeyAsync(Guid tournamentId, Guid matchId, CancellationToken ct)
    {
        var value = await db.BroadcastKeys.Where(k => k.TournamentId == tournamentId && k.MatchId == matchId)
            .Select(k => k.ProtectedKey).SingleOrDefaultAsync(ct);
        if (value is null) return null;
        try
        {
            return Protector(tournamentId, matchId).Unprotect(value);
        }
        catch (CryptographicException)
        {
            throw new ConflictException("Не удалось расшифровать ключ. Введите его заново или обратитесь к администратору.");
        }
    }

    public async Task SaveKeyAsync(Guid tournamentId, Guid matchId, string key, CancellationToken ct)
    {
        var encrypted = Protector(tournamentId, matchId).Protect(key);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO media_broadcast_keys (tournament_id, match_id, protected_key)
            VALUES ({tournamentId}, {matchId}, {encrypted})
            ON CONFLICT (tournament_id, match_id) DO UPDATE SET protected_key = EXCLUDED.protected_key
            """, ct);
    }

    public async Task DeleteKeyAsync(Guid tournamentId, Guid matchId, CancellationToken ct) =>
        await db.BroadcastKeys.Where(k => k.TournamentId == tournamentId && k.MatchId == matchId)
            .ExecuteDeleteAsync(ct);
}
