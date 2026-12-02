using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Rynda.Api.Data;

namespace Rynda.Api.Auth;

/* Служебные команды на dorm (rynda-api-admin …), не через сеть */
public static class AdminCommands
{
    /* Задать (или сбросить, если забыт либо утёк) временный пароль. Пароль — первая строка ввода как есть (без обрезки
       пробелов: при входе они тоже не обрезаются); пустой ввод — пароль придумывается и печатается. Пароль, срок и
       отзыв всех устройств — в одной транзакции: не бывает «пароль сброшен, а старые входы живы» */
    public static async Task<int> SetTemporaryPasswordAsync(IServiceProvider services, string? input, TextWriter output, TextWriter error,
        CancellationToken ct = default)
    {
        var password = input?.TrimEnd('\r', '\n');
        var generated = string.IsNullOrEmpty(password);
        if (generated)
            password = Convert.ToBase64String(RandomNumberGenerator.GetBytes(15)).Replace('+', 'x').Replace('/', 'y');
        if (password!.Length is < AuthEndpoints.MinPasswordLength or > AuthEndpoints.MaxPasswordLength)
        {
            error.WriteLine($"Пароль — от {AuthEndpoints.MinPasswordLength} до {AuthEndpoints.MaxPasswordLength} знаков; не задан.");
            return 2;
        }

        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<RyndaDb>();
        var store = scope.ServiceProvider.GetRequiredService<PasswordStore>();
        var hash = await scope.ServiceProvider.GetRequiredService<PasswordHasher>().HashAsync(password, ct);
        var now = scope.ServiceProvider.GetRequiredService<TimeProvider>().GetUtcNow();

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await store.GetLockedAsync(forUpdate: true, ct);
        await store.SetAsync(hash, temporary: true, ct);
        var revoked = await db.Devices.Where(d => d.RevokedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.RevokedAt, now), ct);
        await tx.CommitAsync(ct);

        output.WriteLine(generated ? $"Временный пароль: {password}" : "Временный пароль задан.");
        output.WriteLine($"Действует сутки. Устройств вышло: {revoked}. При первом входе приложение попросит сменить его на постоянный.");
        return 0;
    }
}
