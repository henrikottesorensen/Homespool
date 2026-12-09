// RemoveLoginAsync, RemovePasskeyAsync and UpdateUserAsync are transcribed from dotnet/aspnetcore at v10.0.12
// (src/Identity/Extensions.Core/src/UserManager.cs), changed as described on each; ClearTwoFactorAsync joins
// its SetTwoFactorEnabledAsync and ResetAuthenticatorKeyAsync into one save.
//
// The MIT License (MIT)
//
// Copyright (c) .NET Foundation and Contributors
//
// All rights reserved.
//
// Permission is hereby granted, free of charge, to any person obtaining a copy
// of this software and associated documentation files (the "Software"), to deal
// in the Software without restriction, including without limitation the rights
// to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
// copies of the Software, and to permit persons to whom the Software is
// furnished to do so, subject to the following conditions:
//
// The above copyright notice and this permission notice shall be included in all
// copies or substantial portions of the Software.
//
// THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
// IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
// FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
// AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
// LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
// OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
// SOFTWARE.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Threading.Tasks;

using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using SimpleBase;

using Homespool.Model.Entities;

namespace Homespool.Host.Accounts;

/// <summary>
/// The framework's user manager, except that a save runs the user validators only when the username or
/// address changed, removing a login or a passkey the account does not hold fails, a closed account's
/// emailed tokens do not verify, and a failed sign-in is counted by an update of the row that parallel
/// requests cannot lose.
/// </summary>
/// <remarks>
/// <para>
/// <b>The framework reports removing a login that is not there as a success.</b> The store deletes
/// the row only if it finds one, and the manager then rotates the stamp and saves regardless, so a
/// caller acting on the result - setting a password in the same transaction, or telling the owner a
/// provider went - acts on a removal that did not happen. <see cref="RemoveLoginAsync"/> refuses
/// instead, before anything is written, and <see cref="RemovePasskeyAsync"/> does the same for a
/// passkey, which the framework treats alike.
/// </para>
/// <para>
/// <b>A write validates only what it changes.</b> The framework ends every write - a failed sign-in
/// counted or reset, a password, a login, a passkey, a recovery code, two-factor on or off - in
/// <see cref="UpdateUserAsync"/>, which ran every <see cref="IUserValidator{TUser}"/> over the whole
/// account first and saved nothing when one refused. A name valid when chosen can be refused later -
/// <see cref="UsernameValidator"/> compares it against every other account, and against rules that
/// can tighten - and the refusal landed on writes that had nothing to do with it: failed sign-ins not
/// counted, so the account never locked out; a recovery code not spent and its sign-in refused; a
/// passkey sign-in refused after its sign count was already saved. The validators check the username
/// and the address and nothing else, so <see cref="UpdateUserAsync"/> now runs them when either
/// changed, and a change of a name or an address is still refused as before, which is a failure the
/// person making it sees.
/// </para>
/// <para>
/// <b>The failed count is written as an update of the row, not a save of the entity.</b> The framework
/// adds one in memory and saves the whole row under the concurrency stamp, so of parallel wrong
/// passwords one save lands and the rest are refused on the stamp and counted as nothing - and a right
/// password that loaded a count above zero saves its reset the same way, and can lose the same race.
/// <see cref="AccessFailedAsync"/> and <see cref="ResetAccessFailedCountAsync(HSUser)"/> write through
/// <see cref="HSUserStore"/>'s conditional updates instead, and
/// <see cref="TakeAccessAttemptAsync"/> counts an attempt before its credential is compared, so a burst
/// cannot all be compared on a count none of it has written.
/// </para>
/// <para>
/// The framework's user-update metric is not recorded for the two removals or the failed count: its
/// meter is private to <see cref="UserManager{TUser}"/>. The framework's own callers of
/// <see cref="UpdateUserAsync"/> still record it.
/// </para>
/// </remarks>
public sealed class HSUserManager : UserManager<HSUser>
{
    private readonly TimeProvider _time;

    public HSUserManager(IUserStore<HSUser> store,
                         IOptions<IdentityOptions> optionsAccessor,
                         IPasswordHasher<HSUser> passwordHasher,
                         IEnumerable<IUserValidator<HSUser>> userValidators,
                         IEnumerable<IPasswordValidator<HSUser>> passwordValidators,
                         ILookupNormalizer keyNormalizer,
                         IdentityErrorDescriber errors,
                         IServiceProvider services,
                         TimeProvider time,
                         ILogger<UserManager<HSUser>> logger)
        : base(store, optionsAccessor, passwordHasher, userValidators, passwordValidators, keyNormalizer, errors, services, logger)
    {
        _time = time;
    }

    /// <summary>The <see cref="IdentityError.Code"/> of a refused <see cref="RemoveLoginAsync"/>.</summary>
    public const string LoginNotHeldCode = "LoginNotHeld";

    /// <summary>The <see cref="IdentityError.Code"/> of a refused <see cref="RemovePasskeyAsync"/>.</summary>
    public const string PasskeyNotHeldCode = "PasskeyNotHeld";

    /// <inheritdoc/>
    /// <remarks>
    /// Fails with <see cref="LoginNotHeldCode"/>, writing nothing, when <paramref name="user"/> has no
    /// login matching both <paramref name="loginProvider"/> and <paramref name="providerKey"/>. The
    /// description is Identity's kind of message, in English: no page offers a login the account does
    /// not hold, so only a forged post or a second submission reaches it.
    /// </remarks>
    public override async Task<IdentityResult> RemoveLoginAsync(HSUser user, string loginProvider, string providerKey)
    {
        ThrowIfDisposed();
        IUserLoginStore<HSUser> loginStore = LoginStore();
        ArgumentNullException.ThrowIfNull(loginProvider);
        ArgumentNullException.ThrowIfNull(providerKey);
        ArgumentNullException.ThrowIfNull(user);

        IList<UserLoginInfo> held = await loginStore.GetLoginsAsync(user, CancellationToken);

        if (!held.Any(login => string.Equals(login.LoginProvider, loginProvider, StringComparison.Ordinal) &&
                               string.Equals(login.ProviderKey, providerKey, StringComparison.Ordinal)))
        {
            return IdentityResult.Failed(new IdentityError
            {
                Code = LoginNotHeldCode,
                Description = "This account has no such login.",
            });
        }

        await loginStore.RemoveLoginAsync(user, loginProvider, providerKey, CancellationToken);
        await ReplaceSecurityStampAsync(user);

        // Validated, normalised and saved as every other update is: UpdateUserAsync runs the user
        // validators, refreshes the normalised name and address, then Store.UpdateAsync.
        return await UpdateUserAsync(user);
    }

    /// <summary>
    /// Forgets <paramref name="user"/>'s second factor: two-factor off, a new authenticator key, and no
    /// recovery codes.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>For an account whose second factor is no longer trusted</b> - its owner re-keying a lost
    /// device, or a recovery an administrator issued to clear it. The recovery codes are part of that
    /// factor: enabling an authenticator mints a set only when the account has none, so codes left
    /// standing here would come back into force, unannounced, beside the new key. Emptied, the next
    /// enable shows a fresh set.
    /// </para>
    /// <para>
    /// <b>One stamp and one save</b>, rather than the framework's two-factor and key resets one after
    /// the other: the three writes land together or not at all, so no caller needs a transaction for
    /// them, and none can leave the flag off while the old key or the old codes still answer.
    /// </para>
    /// </remarks>
    public async Task<IdentityResult> ClearTwoFactorAsync(HSUser user)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(user);

        IUserTwoFactorStore<HSUser> twoFactorStore = Store as IUserTwoFactorStore<HSUser> ??
            throw new NotSupportedException("The user store does not implement IUserTwoFactorStore<HSUser>.");
        IUserAuthenticatorKeyStore<HSUser> keyStore = Store as IUserAuthenticatorKeyStore<HSUser> ??
            throw new NotSupportedException("The user store does not implement IUserAuthenticatorKeyStore<HSUser>.");
        IUserTwoFactorRecoveryCodeStore<HSUser> codeStore = Store as IUserTwoFactorRecoveryCodeStore<HSUser> ??
            throw new NotSupportedException("The user store does not implement IUserTwoFactorRecoveryCodeStore<HSUser>.");

        await twoFactorStore.SetTwoFactorEnabledAsync(user, false, CancellationToken);
        await keyStore.SetAuthenticatorKeyAsync(user, GenerateNewAuthenticatorKey(), CancellationToken);
        await codeStore.ReplaceCodesAsync(user, [], CancellationToken);
        await ReplaceSecurityStampAsync(user);

        return await UpdateUserAsync(user);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// <para>
    /// Fails with <see cref="PasskeyNotHeldCode"/>, writing nothing, when <paramref name="user"/> holds
    /// no passkey with <paramref name="credentialId"/>. The framework's store finds nothing, removes
    /// nothing, and the save after it reports success for a removal that did not happen.
    /// </para>
    /// <para>
    /// <b>The removal is saved with the account row, in one transaction</b>: since 10.0.16 the store only
    /// marks the passkey deleted and leaves the save to <see cref="UpdateUserAsync"/>. A failed result
    /// therefore means the passkey is still there. Two removals racing each other can both pass the
    /// check; the second then finds the row already gone, or the account row's stamp already moved,
    /// and fails with a concurrency failure for a passkey the first one removed.
    /// </para>
    /// </remarks>
    public override async Task<IdentityResult> RemovePasskeyAsync(HSUser user, byte[] credentialId)
    {
        ThrowIfDisposed();
        IUserPasskeyStore<HSUser> passkeyStore = PasskeyStore();
        ArgumentNullException.ThrowIfNull(user);
        ArgumentNullException.ThrowIfNull(credentialId);

        if (await passkeyStore.FindPasskeyAsync(user, credentialId, CancellationToken) is null)
        {
            return IdentityResult.Failed(new IdentityError
            {
                Code = PasskeyNotHeldCode,
                Description = "This account has no such passkey.",
            });
        }

        await passkeyStore.RemovePasskeyAsync(user, credentialId, CancellationToken);

        return await UpdateUserAsync(user);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// The framework's own check, read against the injected <see cref="TimeProvider"/>: the base reads
    /// <see cref="DateTimeOffset.UtcNow"/> and takes no clock, and the lockout end it compares with is
    /// written from the injected one, so the two have to agree or a lockout would be checked on a
    /// different clock from the one that imposed it.
    /// </remarks>
    public override async Task<bool> IsLockedOutAsync(HSUser user)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(user);

        if (Store is not IUserLockoutStore<HSUser> store)
        {
            throw new NotSupportedException("The user store does not implement IUserLockoutStore<HSUser>.");
        }

        if (!await store.GetLockoutEnabledAsync(user, CancellationToken))
        {
            return false;
        }

        DateTimeOffset? lockoutEnd = await store.GetLockoutEndDateAsync(user, CancellationToken);

        return lockoutEnd >= _time.GetUtcNow();
    }

    /// <inheritdoc/>
    /// <remarks>
    /// The framework's arithmetic - at the threshold the lockout starts and the count returns to zero -
    /// as an update of the row rather than an increment in memory saved under the concurrency stamp,
    /// which parallel failures lose. Counts whether or not the account is locked out already, as the
    /// framework does; a caller about to compare a credential wants <see cref="TakeAccessAttemptAsync"/>.
    /// Fails with the framework's concurrency failure only when parallel writes kept the count from
    /// landing at all.
    /// </remarks>
    public override async Task<IdentityResult> AccessFailedAsync(HSUser user)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(user);

        if (Store is not HSUserStore store)
        {
            return await base.AccessFailedAsync(user);
        }

        DateTimeOffset now = _time.GetUtcNow();
        AttemptTicket counted = await store.CountAccessFailureAsync(user,
                                                                    Options.Lockout.MaxFailedAccessAttempts,
                                                                    now,
                                                                    now.Add(Options.Lockout.DefaultLockoutTimeSpan),
                                                                    onlyIfNotLockedOut: false,
                                                                    CancellationToken);

        if (!counted.Taken)
        {
            return IdentityResult.Failed(ErrorDescriber.ConcurrencyFailure());
        }

        LogIfLockedOut(counted);

        return IdentityResult.Success;
    }

    /// <summary>
    /// Counts an attempt at a guessable credential as a failure before it is compared - unless the
    /// account is locked out, when nothing is counted and the ticket says for how long.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>The lockout check and the count are one act</b> - the count lands only on an account that is
    /// not locked out when it is written - so the attempt that reaches the
    /// threshold locks the account out while it is still being compared, and the rest of a burst is
    /// refused unread: a burst is compared as many times as a patient guesser would be, not as many
    /// times as it has requests. A right credential then gives the attempt back, through
    /// <see cref="ResetAccessFailedCountAsync(HSUser, AttemptTicket)"/> or
    /// <see cref="ReturnAccessAttemptAsync"/>.
    /// </para>
    /// <para>
    /// The lockout end is reckoned from the injected <see cref="TimeProvider"/>, the clock
    /// <see cref="IsLockedOutAsync"/> reads. An account with lockout disabled is counted and never
    /// refused, as the framework has it.
    /// </para>
    /// </remarks>
    public async Task<AttemptTicket> TakeAccessAttemptAsync(HSUser user)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(user);

        DateTimeOffset now = _time.GetUtcNow();
        AttemptTicket attempt = await LockoutStore().CountAccessFailureAsync(user,
                                                                             Options.Lockout.MaxFailedAccessAttempts,
                                                                             now,
                                                                             now.Add(Options.Lockout.DefaultLockoutTimeSpan),
                                                                             onlyIfNotLockedOut: true,
                                                                             CancellationToken);

        LogIfLockedOut(attempt);

        return attempt;
    }

    /// <summary>
    /// Gives back an attempt <see cref="TakeAccessAttemptAsync"/> counted whose credential was right,
    /// leaving the rest of the count standing - for a password right while the account still owes a
    /// second factor, whose count the framework keeps until the code is right.
    /// </summary>
    public Task ReturnAccessAttemptAsync(HSUser user, AttemptTicket attempt)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(user);
        ArgumentNullException.ThrowIfNull(attempt);

        if (!attempt.Taken)
        {
            return Task.CompletedTask;
        }

        return LockoutStore().ReturnAccessAttemptAsync(user, Options.Lockout.MaxFailedAccessAttempts, attempt.LockoutImposed, CancellationToken);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// One update, which writes nothing when the count is already zero - the framework's early
    /// return, read from the row rather than from the loaded entity. Never fails: without a stamp
    /// check there is nothing for a parallel write to refuse it on, which is what stops a right
    /// password being refused because a burst of wrong ones saved first.
    /// </remarks>
    public override async Task<IdentityResult> ResetAccessFailedCountAsync(HSUser user)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(user);

        if (Store is not HSUserStore store)
        {
            return await base.ResetAccessFailedCountAsync(user);
        }

        await store.ClearAccessFailedCountAsync(user, imposed: null, CancellationToken);

        return IdentityResult.Success;
    }

    /// <summary>
    /// Clears the failed count after a right credential taken with <see cref="TakeAccessAttemptAsync"/>,
    /// and lifts the lockout that attempt imposed by reaching the threshold, since it was not a guess.
    /// </summary>
    public Task ResetAccessFailedCountAsync(HSUser user, AttemptTicket attempt)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(user);
        ArgumentNullException.ThrowIfNull(attempt);

        return LockoutStore().ClearAccessFailedCountAsync(user, attempt.LockoutImposed, CancellationToken);
    }

    /// <summary>
    /// Spends <paramref name="step"/> for <paramref name="user"/>'s authenticator, when no code has been
    /// accepted for it or a later one; whether it was. <see cref="HSAuthenticatorTokenProvider"/> calls
    /// it for the step a right code matched.
    /// </summary>
    public Task<bool> SpendAuthenticatorStepAsync(HSUser user, long step)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(user);

        HSUserStore store = Store as HSUserStore ??
                            throw new NotSupportedException("Spending an authenticator code needs HSUserStore.");

        return store.SpendAuthenticatorStepAsync(user, step, CancellationToken);
    }

    /// <summary>
    /// The security stamps a change made through this manager has replaced on <paramref name="user"/>
    /// - in the application, during this request, since the manager is scoped to one. Empty when it
    /// changed none, and always empty over a store other than <see cref="HSUserStore"/>.
    /// </summary>
    public IReadOnlyList<string> StampsReplaced(HSUser user)
    {
        return Store is HSUserStore store ? store.StampsReplaced(user) : [];
    }

    /// <inheritdoc/>
    /// <remarks>
    /// <para>
    /// <b>False for a closed account, whatever the token.</b> Every emailed token is redeemed through
    /// here - the password reset, the address confirmation and the address change - and each is
    /// redeemed on a page nobody has to be signed in to reach, so the sign-in gate never sees them. A
    /// closed account answering a reset link would take a password it keeps when it is reopened.
    /// </para>
    /// <para>
    /// Here rather than on the pages because a new page redeeming a token gets the rule without
    /// knowing it exists, and the caller's answer is the one a wrong token gets, so nothing says the
    /// account is closed. The authenticator code does not come through here; the sign-in gate refuses
    /// it before it is compared.
    /// </para>
    /// </remarks>
    public override async Task<bool> VerifyUserTokenAsync(HSUser user, string tokenProvider, string purpose, string token)
    {
        ArgumentNullException.ThrowIfNull(user);

        if (user.DeactivatedAt is not null)
        {
            Logger.LogInformation("An emailed token was refused because account {UserId} is closed.", user.Id);

            return false;
        }

        return await base.VerifyUserTokenAsync(user, tokenProvider, purpose, token);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// <para>
    /// The framework's body - validate, normalise, save - with the validation run only when
    /// <see cref="HSUserStore.NameOrAddressChanged"/> says the username or the address differs from
    /// what was loaded. That is what the validators check, and all they check; an unchanged name and
    /// address leave them nothing to say about this save. The original values, not the normalised
    /// columns, because a rename that only changes case normalises to the same key and must still be
    /// validated. A store that cannot say, or an entity its context is not tracking, is validated.
    /// </para>
    /// <para>
    /// The framework's validation also refuses an account with no security stamp, by throwing. That
    /// check stays on the path that skips the validators.
    /// </para>
    /// </remarks>
    protected override async Task<IdentityResult> UpdateUserAsync(HSUser user)
    {
        bool mayHaveChanged = Store is not HSUserStore store || store.NameOrAddressChanged(user);

        if (mayHaveChanged)
        {
            IdentityResult validated = await ValidateUserAsync(user);

            if (!validated.Succeeded)
            {
                return validated;
            }
        }
        else if (SupportsUserSecurityStamp)
        {
            // Throws for a missing stamp, as ValidateUserAsync's first check does.
            await GetSecurityStampAsync(user);
        }

        await UpdateNormalizedUserNameAsync(user);
        await UpdateNormalizedEmailAsync(user);

        return await Store.UpdateAsync(user, CancellationToken);
    }

    /// <summary>
    /// The framework's <c>UpdateSecurityStampInternal</c> and <c>NewSecurityStamp</c>, both private:
    /// twenty random bytes as unpadded upper-case base32, set without saving. The value is opaque; only
    /// that it changes matters.
    /// </summary>
    private async Task ReplaceSecurityStampAsync(HSUser user)
    {
        if (!SupportsUserSecurityStamp)
        {
            return;
        }

        IUserSecurityStampStore<HSUser> securityStore = Store as IUserSecurityStampStore<HSUser> ??
            throw new NotSupportedException("The user store does not implement IUserSecurityStampStore<HSUser>.");

        string stamp = Base32.Rfc4648.Encode(RandomNumberGenerator.GetBytes(20), padding: false);
        await securityStore.SetSecurityStampAsync(user, stamp, CancellationToken);
    }

    private IUserPasskeyStore<HSUser> PasskeyStore()
    {
        return Store as IUserPasskeyStore<HSUser> ??
               throw new NotSupportedException("The user store does not implement IUserPasskeyStore<HSUser>.");
    }

    private void LogIfLockedOut(AttemptTicket attempt)
    {
        if (attempt.LockoutImposed is not null)
        {
            Logger.LogDebug("User is locked out.");
        }
    }

    private HSUserStore LockoutStore()
    {
        return Store as HSUserStore ??
               throw new NotSupportedException("Counting a sign-in attempt before it is compared needs HSUserStore.");
    }

    private IUserLoginStore<HSUser> LoginStore()
    {
        return Store as IUserLoginStore<HSUser> ??
               throw new NotSupportedException("The user store does not implement IUserLoginStore<HSUser>.");
    }
}
