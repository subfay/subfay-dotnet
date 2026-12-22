using System.Collections.ObjectModel;
using System.Text.Json;

namespace Subfay;

/// <summary>
/// The Subfay SDK: customers, entitlements, purchase validation, offerings and
/// paywall config, and consumable balances. Feature-for-feature the same as the
/// React Native SDK (<c>@subfay/react-native</c>).
/// </summary>
/// <remarks>
/// The SDK does not run store transactions itself. Take the purchase with your
/// store library (StoreKit / Play Billing, e.g. Plugin.InAppBilling), then hand the
/// result to <see cref="ValidatePurchaseAsync(PurchaseReceipt, string?, CancellationToken)"/>.
/// The backend asks Apple or Google whether it is real; the app never decides what
/// a purchase is worth.
/// </remarks>
public class Subfay
{
    /// <summary>The SDK version, also sent in the User-Agent.</summary>
    public const string Version = "1.2.0";

    private const string SessionKey = "subfay_session_v2";
    private const string DeviceIdKey = "subfay_device_id";
    private static readonly string[] LegacyKeys = { "subfay_customer", "subfay_entitlements", "subfay_last_sync" };

    private static readonly Lazy<Subfay> _instance = new(() => new Subfay());

    /// <summary>The shared instance. Most apps use only this.</summary>
    public static Subfay Instance => _instance.Value;

    private readonly object _gate = new();
    private readonly SemaphoreSlim _authGate = new(1, 1);
    private readonly ObservableCollection<string> _entitlements = new();
    private readonly List<Action<IReadOnlyList<string>>> _observers = new();

    private Configuration? _configuration;
    private ApiClient? _client;
    private ISubfayStorage _storage = new FileStorage();
    private Action<Action>? _dispatch;

    private Customer? _identity;
    private DateTimeOffset? _tokenExpiresAt;
    private CustomerProfile? _profile;
    private List<EntitlementInfo> _detail = new();
    private List<string> _keys = new();
    private DateTimeOffset _syncedAt = DateTimeOffset.MinValue;

    /// <summary>
    /// A separate instance, mainly for tests and dependency injection. Apps normally
    /// use <see cref="Instance"/>.
    /// </summary>
    public Subfay()
    {
        Entitlements = new ReadOnlyObservableCollection<string>(_entitlements);
    }

    /// <summary>Active entitlement keys, kept current on the UI thread (MVVM-friendly).</summary>
    public ReadOnlyObservableCollection<string> Entitlements { get; }

    /// <summary>Raised when the set of active entitlements changes. Not raised when a refresh confirms the same set.</summary>
    public event EventHandler<EntitlementsChangedEventArgs>? EntitlementsChanged;

    /// <summary>
    /// Raised after a customer is identified or restored from the saved session, and
    /// after logout (with null). Raised on the calling thread, not the UI thread.
    /// Subfay.Maui uses it to finish store purchases that were waiting for a customer.
    /// </summary>
    public event EventHandler<CustomerChangedEventArgs>? CustomerChanged;

    public bool IsConfigured
    {
        get { lock (_gate) return _client != null; }
    }

    /// <summary>
    /// True when the entitlements on hand came from the saved session or a refresh
    /// since failed, typically because the device is offline. They are still the
    /// user's last known access, just not confirmed this session.
    /// </summary>
    public bool IsStale { get; private set; }

    /// <summary>
    /// The value to put in the purchase so the store's own notifications reach the
    /// right user: Apple's <c>appAccountToken</c> and Google's
    /// <c>obfuscatedAccountId</c>. It is Subfay's customer id, a GUID with no
    /// personal data. Null before <see cref="IdentifyAsync"/>.
    /// </summary>
    public Guid? AccountToken
    {
        get
        {
            lock (_gate) return Guid.TryParse(_identity?.Id, out var id) ? id : null;
        }
    }

    // ======================================================================
    // Lifecycle
    // ======================================================================

    /// <summary>
    /// Configures the SDK. Call once at startup, before anything else. Restores the
    /// previous session so paid content shows on the first frame.
    /// </summary>
    /// <param name="apiKey">
    /// The publishable key (<c>pk_live_</c> or <c>pk_test_</c>). A secret <c>sk_</c>
    /// key is refused: it would ship inside the app where anyone can read it.
    /// </param>
    /// <param name="environment">Must match the key: Sandbox takes pk_test_, Production takes pk_live_.</param>
    /// <param name="options">Optional settings; see <see cref="ConfigOptions"/>.</param>
    public async Task ConfigureAsync(
        string apiKey,
        Environment environment = Environment.Production,
        ConfigOptions? options = null)
    {
        ValidateKey(apiKey, environment);
        options ??= new ConfigOptions();

        var context = SynchronizationContext.Current;
        var baseUrl = options.BaseURL ?? environment.GetBaseURL();
        var client = new ApiClient(apiKey, baseUrl, TimeSpan.FromMilliseconds(options.Timeout), options.HttpMessageHandler);

        lock (_gate)
        {
            _client?.Dispose();
            _client = client;
            _configuration = new Configuration(apiKey, environment, options);
            _storage = options.Storage ?? new FileStorage();
            _dispatch = options.MainThreadDispatcher
                        ?? (context != null ? a => context.Post(_ => a(), null) : null);
            _identity = null;
            _profile = null;
            _tokenExpiresAt = null;
            _detail = new();
            _syncedAt = DateTimeOffset.MinValue;
            IsStale = false;
        }

        client.DeviceId = await LoadOrCreateDeviceIdAsync().ConfigureAwait(false);
        await RestoreSessionAsync().ConfigureAwait(false);

        Log($"SDK {Version} configured for {environment}", LogLevel.Info);
    }

    /// <summary>
    /// Clears the customer and cached entitlements. The SDK stays configured, so a
    /// later <see cref="IdentifyAsync"/> works without reconfiguring.
    /// </summary>
    public async Task LogoutAsync()
    {
        var client = RequireClient();
        lock (_gate)
        {
            _identity = null;
            _profile = null;
            _tokenExpiresAt = null;
            _detail = new();
            _syncedAt = DateTimeOffset.MinValue;
            IsStale = false;
            client.Token = null;
        }
        await SafeStorage(() => _storage.RemoveAsync(SessionKey)).ConfigureAwait(false);
        SetKeys(new List<string>());
        RaiseCustomerChanged(null);
        Log("User logged out", LogLevel.Info);
    }

    // ======================================================================
    // Customer
    // ======================================================================

    /// <summary>
    /// Identifies the user with your own user id and fetches their entitlements.
    /// Safe to call on every launch; the same id is always the same customer.
    /// </summary>
    public async Task<Customer> IdentifyAsync(string externalUserId, CancellationToken cancellationToken = default)
    {
        var client = RequireClient();
        if (string.IsNullOrWhiteSpace(externalUserId))
        {
            throw new SubfayException("A user id is required.", SubfayExceptionType.ValidationError);
        }

        Log($"Identifying user: {externalUserId}", LogLevel.Debug);

        bool sameUser;
        lock (_gate) sameUser = _identity?.ExternalId == externalUserId;

        var identity = await AuthenticateAsync(client, externalUserId, cancellationToken).ConfigureAwait(false);
        lock (_gate)
        {
            _profile = null;
            if (!sameUser)
            {
                // Another user's entitlements must not leak into this one.
                _detail = new();
                _syncedAt = DateTimeOffset.MinValue;
            }
        }
        if (!sameUser) SetKeys(new List<string>());

        await SyncEntitlementsAsync(cancellationToken).ConfigureAwait(false);
        RaiseCustomerChanged(Clone(identity));
        return Clone(identity);
    }

    /// <summary>The identified user, or null before <see cref="IdentifyAsync"/>.</summary>
    public Task<Customer?> GetCurrentCustomerAsync()
    {
        lock (_gate) return Task.FromResult(_identity == null ? null : Clone(_identity));
    }

    /// <summary>
    /// The full profile (email, locale, custom attributes). Cached after the first
    /// call; pass <paramref name="refresh"/> to refetch.
    /// </summary>
    public async Task<CustomerProfile> GetCustomerProfileAsync(bool refresh = false, CancellationToken cancellationToken = default)
    {
        var client = RequireClient();
        RequireIdentity();
        lock (_gate)
        {
            if (_profile != null && !refresh) return _profile;
        }
        var profile = await CustomerCallAsync(ct => client.GetAsync<CustomerProfile>("/customers/me", true, ct), cancellationToken).ConfigureAwait(false);
        lock (_gate) _profile = profile;
        return profile;
    }

    /// <summary>Updates the customer's profile and returns the result.</summary>
    public async Task<CustomerProfile> UpdateCustomerAsync(CustomerUpdate update, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(update);
        var client = RequireClient();
        RequireIdentity();
        var profile = await CustomerCallAsync(ct => client.PatchAsync<CustomerProfile>("/customers/me", update, true, ct), cancellationToken).ConfigureAwait(false);
        lock (_gate) _profile = profile;
        return profile;
    }

    // ======================================================================
    // Entitlements
    // ======================================================================

    /// <summary>
    /// Active entitlement keys. Served from cache; when the cache is older than
    /// <see cref="ConfigOptions.StaleAfter"/> it is refreshed first (and kept if the
    /// refresh fails). Empty before <see cref="IdentifyAsync"/>.
    /// </summary>
    public async Task<IEnumerable<string>> GetEntitlementsAsync()
    {
        RequireClient();
        await RefreshIfStaleAsync().ConfigureAwait(false);
        lock (_gate) return _keys.ToList();
    }

    /// <summary>Active entitlements with their expiry, served like <see cref="GetEntitlementsAsync"/>.</summary>
    public async Task<IReadOnlyList<EntitlementInfo>> GetEntitlementDetailsAsync()
    {
        RequireClient();
        await RefreshIfStaleAsync().ConfigureAwait(false);
        lock (_gate) return _detail.ToList();
    }

    public async Task<bool> HasEntitlementAsync(string key)
    {
        var keys = await GetEntitlementsAsync().ConfigureAwait(false);
        return keys.Contains(key);
    }

    /// <summary>
    /// Refetches entitlements. On a network failure the cached values are kept and
    /// <see cref="IsStale"/> is set instead of throwing: a user who is offline keeps
    /// the access they paid for. A rejected key or token does throw, because that is
    /// a wiring problem you need to see.
    /// </summary>
    public async Task<IEnumerable<string>> SyncEntitlementsAsync(CancellationToken cancellationToken = default)
    {
        var client = RequireClient();
        RequireIdentity();

        Log("Fetching entitlements from server", LogLevel.Debug);
        try
        {
            var items = await CustomerCallAsync(
                ct => client.GetAsync<List<EntitlementDto>>("/customers/me/entitlements", true, ct),
                cancellationToken).ConfigureAwait(false);

            var active = KeepFurthestExpiry((items ?? new()).Where(e => e.IsActive && !string.IsNullOrEmpty(e.Key)).Select(e => e.ToInfo()));
            var keys = active.Select(e => e.Key).ToList();
            lock (_gate)
            {
                _detail = active;
                _syncedAt = DateTimeOffset.UtcNow;
                IsStale = false;
            }
            SetKeys(keys);
            await PersistAsync().ConfigureAwait(false);
            Log($"Entitlements: {string.Join(", ", keys)}", LogLevel.Info);
            return keys;
        }
        catch (SubfayException ex) when (IsTransient(ex))
        {
            Log($"Entitlement refresh failed, keeping cache: {ex.Message}", LogLevel.Warning);
            lock (_gate)
            {
                IsStale = true;
                return _keys.ToList();
            }
        }
    }

    /// <summary>
    /// Refreshes entitlements when the cache is older than
    /// <see cref="ConfigOptions.StaleAfter"/>. Call it from <c>App.OnResume()</c>.
    /// Never throws for network problems.
    /// </summary>
    public async Task RefreshIfStaleAsync(CancellationToken cancellationToken = default)
    {
        bool due;
        lock (_gate)
        {
            if (_client == null || _identity == null || _configuration == null) return;
            due = DateTimeOffset.UtcNow - _syncedAt >= TimeSpan.FromMilliseconds(_configuration.Options.StaleAfter);
        }
        if (due)
        {
            await SyncEntitlementsAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Calls <paramref name="listener"/> whenever the active set changes. Dispose the
    /// result to stop.
    /// </summary>
    public IDisposable ObserveEntitlements(Action<IReadOnlyList<string>> listener)
    {
        ArgumentNullException.ThrowIfNull(listener);
        lock (_gate) _observers.Add(listener);
        return new Unsubscriber(() =>
        {
            lock (_gate) _observers.Remove(listener);
        });
    }

    // ======================================================================
    // Purchases
    // ======================================================================

    /// <summary>
    /// Sends a completed store purchase to Subfay, which checks it with Apple or
    /// Google and grants what the product maps to. Call it as soon as the store
    /// reports success, before finishing (iOS) or acknowledging (Android) the
    /// transaction. On success entitlements are refreshed, so
    /// <see cref="HasEntitlementAsync"/> already reflects the purchase.
    /// </summary>
    /// <param name="receipt">Build with <see cref="PurchaseReceipt.Apple"/> or <see cref="PurchaseReceipt.Google"/>.</param>
    /// <param name="appUserId">Defaults to the identified user.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    public async Task<ValidatePurchaseResult> ValidatePurchaseAsync(
        PurchaseReceipt receipt,
        string? appUserId = null,
        CancellationToken cancellationToken = default)
    {
        var result = await ValidateCoreAsync(receipt, appUserId, cancellationToken).ConfigureAwait(false);
        if (result.IsValid)
        {
            await SyncAfterPurchaseAsync(cancellationToken).ConfigureAwait(false);
        }
        return result;
    }

    /// <summary>Validates an App Store purchase by its StoreKit transaction id.</summary>
    public Task<ValidatePurchaseResult> ValidateApplePurchaseAsync(string transactionId, CancellationToken cancellationToken = default) =>
        ValidatePurchaseAsync(PurchaseReceipt.Apple(transactionId), null, cancellationToken);

    /// <summary>Validates a Google Play purchase. All three values come from the Play Billing purchase.</summary>
    public Task<ValidatePurchaseResult> ValidateGooglePurchaseAsync(
        string packageName, string productId, string purchaseToken, CancellationToken cancellationToken = default) =>
        ValidatePurchaseAsync(PurchaseReceipt.Google(packageName, productId, purchaseToken), null, cancellationToken);

    /// <summary>
    /// Restores purchases: validates every purchase the store returns for this
    /// device's account (StoreKit's current entitlements, Play Billing's
    /// queryPurchases), then refreshes entitlements once. One failing receipt does
    /// not stop the others; each verdict is in the result.
    /// </summary>
    public async Task<RestoreResult> RestorePurchasesAsync(
        IEnumerable<PurchaseReceipt> purchases,
        string? appUserId = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(purchases);
        RequireClient();
        if (appUserId == null) RequireIdentity();

        var result = new RestoreResult();
        var seen = new HashSet<string>();
        foreach (var receipt in purchases)
        {
            if (receipt == null) continue;
            if (!seen.Add($"{receipt.Platform}:{receipt.TransactionId ?? receipt.ReceiptData}")) continue;
            try
            {
                var verdict = await ValidateCoreAsync(receipt, appUserId, cancellationToken).ConfigureAwait(false);
                result.Items.Add((receipt, verdict, null));
            }
            catch (SubfayException ex) when (ex.Type is not (SubfayExceptionType.NotConfigured or SubfayExceptionType.AuthenticationError))
            {
                result.Items.Add((receipt, null, ex));
            }
        }

        await SyncAfterPurchaseAsync(cancellationToken).ConfigureAwait(false);
        lock (_gate) result.Entitlements = _keys.ToList();
        return result;
    }

    // ======================================================================
    // Offerings & paywall
    // ======================================================================

    /// <summary>
    /// The current offering: its plans, the identified user's plan (for
    /// upgrade/downgrade labels) and the dashboard paywall design. Null when no
    /// offering is marked current, so you can fall back to your own UI. Works before
    /// <see cref="IdentifyAsync"/>.
    /// </summary>
    public async Task<CurrentOffering?> GetCurrentOfferingAsync(CancellationToken cancellationToken = default)
    {
        var client = RequireClient();
        string query;
        lock (_gate)
        {
            query = _identity != null && Guid.TryParse(_identity.Id, out _)
                ? "?customerId=" + Uri.EscapeDataString(_identity.Id)
                : string.Empty;
        }
        try
        {
            return await client.GetAsync<CurrentOffering>("/offerings/current" + query, false, cancellationToken).ConfigureAwait(false);
        }
        catch (SubfayException ex) when (ex.Type == SubfayExceptionType.NotFound)
        {
            return null;
        }
    }

    /// <summary>The current offering wrapped with the paywall's selection and label logic.</summary>
    public async Task<PaywallState> GetPaywallAsync(CancellationToken cancellationToken = default) =>
        new PaywallState(await GetCurrentOfferingAsync(cancellationToken).ConfigureAwait(false));

    // ======================================================================
    // Balances
    // ======================================================================

    /// <summary>
    /// Consumable balances (coins, credits). Never cached: a stale count that lets
    /// someone spend twice is worse than none.
    /// </summary>
    public async Task<IReadOnlyList<ConsumableBalance>> GetBalancesAsync(CancellationToken cancellationToken = default)
    {
        var client = RequireClient();
        RequireIdentity();
        var balances = await CustomerCallAsync(ct => client.GetAsync<List<ConsumableBalance>>("/customers/me/balances", true, ct), cancellationToken).ConfigureAwait(false);
        return balances ?? new List<ConsumableBalance>();
    }

    /// <summary>The balance of one product; 0 when the customer has none.</summary>
    public async Task<long> GetBalanceAsync(string productId, CancellationToken cancellationToken = default)
    {
        var client = RequireClient();
        RequireIdentity();
        if (string.IsNullOrWhiteSpace(productId)) throw new SubfayException("A product id is required.", SubfayExceptionType.ValidationError);
        var balance = await CustomerCallAsync(
            ct => client.GetAsync<ConsumableBalance>($"/customers/me/balances/{Uri.EscapeDataString(productId)}", true, ct),
            cancellationToken).ConfigureAwait(false);
        return balance?.Balance ?? 0;
    }

    /// <summary>
    /// Spends from a balance and returns the new balance. <paramref name="idempotencyKey"/>
    /// should name the action, not the attempt (e.g. "unlock-level-12"), so a retry
    /// after a dropped response does not charge twice. There is no grant here:
    /// granting needs the secret key and belongs on your server.
    /// </summary>
    public async Task<long> ConsumeAsync(
        string productId,
        long amount,
        string idempotencyKey,
        string? reason = null,
        CancellationToken cancellationToken = default)
    {
        var client = RequireClient();
        RequireIdentity();
        if (string.IsNullOrWhiteSpace(productId)) throw new SubfayException("A product id is required.", SubfayExceptionType.ValidationError);
        if (amount <= 0) throw new SubfayException("Amount must be positive.", SubfayExceptionType.ValidationError);
        if (string.IsNullOrWhiteSpace(idempotencyKey)) throw new SubfayException("An idempotency key is required.", SubfayExceptionType.ValidationError);

        var body = new ConsumeBody { Amount = amount, IdempotencyKey = idempotencyKey, Reason = reason };
        var result = await CustomerCallAsync(
            ct => client.PostAsync<BalanceOperation>($"/customers/me/balances/{Uri.EscapeDataString(productId)}/consume", body, true, ct),
            cancellationToken).ConfigureAwait(false);
        return result.NewBalance;
    }

    // ======================================================================
    // Internals
    // ======================================================================

    private async Task<ValidatePurchaseResult> ValidateCoreAsync(PurchaseReceipt receipt, string? appUserId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        var client = RequireClient();
        string? userId = appUserId;
        lock (_gate) userId ??= _identity?.ExternalId;
        if (string.IsNullOrEmpty(userId))
        {
            throw new SubfayException(
                "Call IdentifyAsync() before validating a purchase, or pass appUserId.",
                SubfayExceptionType.NotIdentified);
        }

        Log($"Validating purchase {receipt}", LogLevel.Debug);
        var body = new ValidateBody
        {
            Platform = receipt.PlatformName,
            TransactionId = receipt.TransactionId,
            ReceiptData = receipt.ReceiptData,
            AppUserId = userId
        };
        var dto = await client.PostAsync<ValidateDto>("/iap/validate", body, false, ct).ConfigureAwait(false);
        return dto?.ToResult() ?? new ValidatePurchaseResult { IsValid = false, ErrorMessage = "Empty response." };
    }

    private async Task SyncAfterPurchaseAsync(CancellationToken ct)
    {
        bool identified;
        lock (_gate) identified = _identity != null;
        if (!identified) return;
        try
        {
            await SyncEntitlementsAsync(ct).ConfigureAwait(false);
        }
        catch (SubfayException ex) when (ex.Type != SubfayExceptionType.NotConfigured)
        {
            lock (_gate) IsStale = true;
        }
    }

    private async Task<Customer> AuthenticateAsync(ApiClient client, string externalId, CancellationToken ct)
    {
        await _authGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var response = await client.PostAsync<IdentifyDto>(
                "/customers/identify",
                new IdentifyBody { ExternalId = externalId, DeviceId = client.DeviceId },
                false,
                ct).ConfigureAwait(false);

            if (response == null || string.IsNullOrEmpty(response.Token))
            {
                throw new SubfayException("The identify response had no token.", SubfayExceptionType.ServerError);
            }
            if (!string.IsNullOrEmpty(response.DeviceWarning))
            {
                Log($"Device warning: {response.DeviceWarning}", LogLevel.Warning);
            }

            var identity = new Customer
            {
                Id = response.CustomerId,
                ExternalId = string.IsNullOrEmpty(response.ExternalId) ? externalId : response.ExternalId,
                IsNewCustomer = response.IsNewCustomer
            };
            lock (_gate)
            {
                client.Token = response.Token;
                _tokenExpiresAt = response.ExpiresAt == default
                    ? null
                    : new DateTimeOffset(DateTime.SpecifyKind(response.ExpiresAt, DateTimeKind.Utc));
                _identity = identity;
            }
            await PersistAsync().ConfigureAwait(false);
            return identity;
        }
        finally
        {
            _authGate.Release();
        }
    }

    /// <summary>
    /// Runs a call that needs the customer token. The token lasts 24 hours; when it
    /// has run out (or the server rejects it) the SDK identifies the same user again
    /// and retries once, so a session restored days later keeps working.
    /// </summary>
    private async Task<T> CustomerCallAsync<T>(Func<CancellationToken, Task<T>> call, CancellationToken ct)
    {
        var client = RequireClient();
        string? externalId;
        bool expired;
        lock (_gate)
        {
            externalId = _identity?.ExternalId;
            expired = _tokenExpiresAt is { } exp && exp <= DateTimeOffset.UtcNow.AddMinutes(1);
        }

        if (externalId != null && (expired || string.IsNullOrEmpty(client.Token)))
        {
            await AuthenticateAsync(client, externalId, ct).ConfigureAwait(false);
        }

        try
        {
            return await call(ct).ConfigureAwait(false);
        }
        catch (SubfayException ex) when (ex.Type == SubfayExceptionType.AuthenticationError && externalId != null)
        {
            Log("Customer token rejected; identifying again", LogLevel.Debug);
            await AuthenticateAsync(client, externalId, ct).ConfigureAwait(false);
            return await call(ct).ConfigureAwait(false);
        }
    }

    private static bool IsTransient(SubfayException ex) =>
        ex.Type is SubfayExceptionType.NetworkError
            or SubfayExceptionType.Timeout
            or SubfayExceptionType.ServerError
            or SubfayExceptionType.RateLimited;

    private void SetKeys(List<string> keys)
    {
        List<Action<IReadOnlyList<string>>> observers;
        bool changed;
        lock (_gate)
        {
            changed = !SameKeys(keys, _keys);
            _keys = keys;
            observers = _observers.ToList();
        }
        if (!changed) return;

        var snapshot = keys.ToList();
        Dispatch(() =>
        {
            _entitlements.Clear();
            foreach (var key in snapshot) _entitlements.Add(key);
            EntitlementsChanged?.Invoke(this, new EntitlementsChangedEventArgs(snapshot));
            foreach (var observer in observers)
            {
                try { observer(snapshot); }
                catch (Exception e) { Log($"Entitlement observer threw: {e.Message}", LogLevel.Error); }
            }
        });
    }

    private void RaiseCustomerChanged(Customer? customer)
    {
        try
        {
            CustomerChanged?.Invoke(this, new CustomerChangedEventArgs(customer));
        }
        catch (Exception e)
        {
            Log($"CustomerChanged handler threw: {e.Message}", LogLevel.Error);
        }
    }

    private void Dispatch(Action action)
    {
        Action<Action>? dispatch;
        lock (_gate) dispatch = _dispatch;
        if (dispatch == null) action();
        else dispatch(action);
    }

    private async Task<string> LoadOrCreateDeviceIdAsync()
    {
        // The backend binds the customer token to a device. Without a stable id it
        // fingerprints the request, IP address included, so every network change
        // would look like a new device and eventually hit the device limit.
        var existing = await SafeStorageGet(DeviceIdKey).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(existing)) return existing;
        var id = Guid.NewGuid().ToString("N");
        await SafeStorage(() => _storage.SetAsync(DeviceIdKey, id)).ConfigureAwait(false);
        return id;
    }

    private async Task RestoreSessionAsync()
    {
        foreach (var key in LegacyKeys)
        {
            // 1.0 kept a locally invented customer; it never matched a server customer.
            await SafeStorage(() => _storage.RemoveAsync(key)).ConfigureAwait(false);
        }

        var raw = await SafeStorageGet(SessionKey).ConfigureAwait(false);
        if (string.IsNullOrEmpty(raw)) return;

        Session? session;
        try
        {
            session = JsonSerializer.Deserialize<Session>(raw, ApiClient.JsonOptions);
        }
        catch (JsonException)
        {
            await SafeStorage(() => _storage.RemoveAsync(SessionKey)).ConfigureAwait(false);
            return;
        }
        if (session?.Identity == null || string.IsNullOrEmpty(session.Token)) return;

        List<string> keys;
        lock (_gate)
        {
            _identity = session.Identity;
            _tokenExpiresAt = session.TokenExpiresAt;
            _detail = session.Entitlements ?? new();
            _syncedAt = session.SyncedAt;
            IsStale = true;
            _client!.Token = session.Token;
            keys = _detail.Select(e => e.Key).ToList();
        }
        SetKeys(keys);
        RaiseCustomerChanged(Clone(session.Identity));
    }

    private async Task PersistAsync()
    {
        Session session;
        lock (_gate)
        {
            if (_identity == null || _client?.Token == null) return;
            session = new Session
            {
                Token = _client.Token,
                TokenExpiresAt = _tokenExpiresAt,
                Identity = Clone(_identity),
                Entitlements = _detail.ToList(),
                SyncedAt = _syncedAt
            };
        }
        await SafeStorage(() => _storage.SetAsync(SessionKey, JsonSerializer.Serialize(session, ApiClient.JsonOptions))).ConfigureAwait(false);
    }

    private async Task<string?> SafeStorageGet(string key)
    {
        try
        {
            return await _storage.GetAsync(key).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            Log($"Storage read failed: {e.Message}", LogLevel.Warning);
            return null;
        }
    }

    private async Task SafeStorage(Func<Task> action)
    {
        try
        {
            await action().ConfigureAwait(false);
        }
        catch (Exception e)
        {
            Log($"Storage write failed: {e.Message}", LogLevel.Warning);
        }
    }

    private ApiClient RequireClient()
    {
        lock (_gate)
        {
            return _client ?? throw new SubfayException(
                "SDK not configured. Call ConfigureAsync() first.",
                SubfayExceptionType.NotConfigured);
        }
    }

    private void RequireIdentity()
    {
        lock (_gate)
        {
            if (_identity == null)
            {
                throw new SubfayException(
                    "No customer identified. Call IdentifyAsync() first.",
                    SubfayExceptionType.NotIdentified);
            }
        }
    }

    internal static void ValidateKey(string apiKey, Environment environment)
    {
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            throw new SubfayException("An API key is required.", SubfayExceptionType.InvalidConfiguration);
        }
        if (apiKey.StartsWith("sk_", StringComparison.Ordinal))
        {
            throw new SubfayException(
                "Refusing to use a secret key in a client app. Pass the publishable pk_ key from the same app; the sk_ key belongs on your server only.",
                SubfayExceptionType.InvalidConfiguration);
        }
        if (!apiKey.StartsWith("pk_", StringComparison.Ordinal))
        {
            var shown = apiKey.Length > 8 ? apiKey[..8] + "…" : apiKey;
            throw new SubfayException(
                $"Unrecognised API key format '{shown}'. Expected a publishable key beginning with pk_live_ or pk_test_.",
                SubfayExceptionType.InvalidConfiguration);
        }
        var expected = environment == Environment.Sandbox ? "pk_test_" : "pk_live_";
        if (!apiKey.StartsWith(expected, StringComparison.Ordinal))
        {
            throw new SubfayException(
                $"Key/environment mismatch: environment is {environment} but the key does not start with {expected}. Use the key issued for that environment.",
                SubfayExceptionType.InvalidConfiguration);
        }
    }

    /// <summary>
    /// A renewal that overlaps the term it replaces arrives as two grants of one key;
    /// keep the one that lasts longest (null expiry = lifetime).
    /// </summary>
    internal static List<EntitlementInfo> KeepFurthestExpiry(IEnumerable<EntitlementInfo> entitlements)
    {
        var best = new Dictionary<string, EntitlementInfo>();
        var order = new List<string>();
        foreach (var e in entitlements)
        {
            if (!best.TryGetValue(e.Key, out var current))
            {
                best[e.Key] = e;
                order.Add(e.Key);
                continue;
            }
            if (current.ExpiresAt == null) continue;
            if (e.ExpiresAt == null || e.ExpiresAt > current.ExpiresAt) best[e.Key] = e;
        }
        return order.Select(k => best[k]).ToList();
    }

    private static bool SameKeys(IReadOnlyCollection<string> a, IReadOnlyCollection<string> b) =>
        a.Count == b.Count && a.OrderBy(x => x, StringComparer.Ordinal).SequenceEqual(b.OrderBy(x => x, StringComparer.Ordinal));

    private static Customer Clone(Customer c) => new()
    {
        Id = c.Id,
        ExternalId = c.ExternalId,
        IsNewCustomer = c.IsNewCustomer,
        Email = c.Email,
        DisplayName = c.DisplayName
    };

    private void Log(string message, LogLevel level)
    {
        var configuration = _configuration;
        if (configuration == null) return;
        if (level < configuration.Options.LogLevel) return;
        System.Diagnostics.Debug.WriteLine($"[Subfay] {level}: {message}");
    }

    private sealed class Unsubscriber : IDisposable
    {
        private Action? _dispose;
        public Unsubscriber(Action dispose) => _dispose = dispose;
        public void Dispose() => Interlocked.Exchange(ref _dispose, null)?.Invoke();
    }

    // ---- wire models -------------------------------------------------------

    private sealed class Session
    {
        public string? Token { get; set; }
        public DateTimeOffset? TokenExpiresAt { get; set; }
        public Customer? Identity { get; set; }
        public List<EntitlementInfo>? Entitlements { get; set; }
        public DateTimeOffset SyncedAt { get; set; }
    }

    private sealed class IdentifyBody
    {
        public string ExternalId { get; set; } = string.Empty;
        public string? DeviceId { get; set; }
    }

    private sealed class IdentifyDto
    {
        public string CustomerId { get; set; } = string.Empty;
        public string ExternalId { get; set; } = string.Empty;
        public string Token { get; set; } = string.Empty;
        public bool IsNewCustomer { get; set; }
        public DateTime ExpiresAt { get; set; }
        public string? DeviceId { get; set; }
        public string? DeviceWarning { get; set; }
    }

    internal sealed class EntitlementDto
    {
        public string Key { get; set; } = string.Empty;
        public bool IsActive { get; set; }
        public DateTime? ExpiresAt { get; set; }
        public DateTime? ActiveUntil { get; set; }
        public DateTime? ActiveFrom { get; set; }
        public string? Source { get; set; }

        public EntitlementInfo ToInfo() => new()
        {
            Key = Key,
            IsActive = IsActive,
            ExpiresAt = ExpiresAt ?? ActiveUntil,
            ActiveFrom = ActiveFrom,
            Source = Source
        };
    }

    private sealed class ValidateBody
    {
        public string Platform { get; set; } = string.Empty;
        public string? TransactionId { get; set; }
        public string? ReceiptData { get; set; }
        public string AppUserId { get; set; } = string.Empty;
    }

    private sealed class ValidateDto
    {
        public bool IsValid { get; set; }
        public List<EntitlementDto>? ActiveEntitlements { get; set; }
        public Dictionary<string, DateTime?>? ExpirationDates { get; set; }
        public string? ErrorMessage { get; set; }

        public ValidatePurchaseResult ToResult() => new()
        {
            IsValid = IsValid,
            ActiveEntitlements = (ActiveEntitlements ?? new()).Select(e => e.ToInfo()).ToList(),
            ExpirationDates = ExpirationDates ?? new(),
            ErrorMessage = ErrorMessage
        };
    }

    private sealed class ConsumeBody
    {
        public long Amount { get; set; }
        public string IdempotencyKey { get; set; } = string.Empty;
        public string? Reason { get; set; }
    }

    private sealed class BalanceOperation
    {
        public string ProductId { get; set; } = string.Empty;
        public long PreviousBalance { get; set; }
        public long NewBalance { get; set; }
        public long Amount { get; set; }
        public bool WasIdempotent { get; set; }
    }
}
