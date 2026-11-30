namespace AutoAnthony;

/// <summary>Owns registrations until the first dispatch, then publishes the route table for lock-free reads.</summary>
internal sealed class ComponentRouteRegistry<T>(string routeKind, string freezeMessage) where T : class
{
    private readonly object _sync = new();
    private readonly Dictionary<(string Opcode, string Variant), T> _routes = [];
    private readonly HashSet<string> _packages = new(StringComparer.Ordinal);
    private volatile bool _frozen;

    internal bool IsFrozen => _frozen;

    internal IReadOnlyList<(string Opcode, string Variant)> Routes
    {
        get
        {
            lock (_sync)
                return _routes.Keys.OrderBy(route => route.Opcode, StringComparer.Ordinal)
                    .ThenBy(route => route.Variant, StringComparer.Ordinal).ToArray();
        }
    }

    internal IReadOnlyList<string> Packages
    {
        get { lock (_sync) return _packages.OrderBy(id => id, StringComparer.Ordinal).ToArray(); }
    }

    internal void Register(string opcode, string variant, T implementation)
    {
        ValidateRoute(opcode, variant);
        ArgumentNullException.ThrowIfNull(implementation);
        lock (_sync)
        {
            EnsureOpen();
            if (!_routes.TryAdd((opcode, variant), implementation))
                throw Conflict(opcode, variant);
        }
    }

    internal void RegisterPackage<TRegistration>(string packageId, IEnumerable<TRegistration> routes,
        Func<TRegistration, (string Opcode, string Variant, T Implementation)> unpack) where TRegistration : class
    {
        ValidateId(packageId, nameof(packageId), allowEmpty: false);
        ArgumentNullException.ThrowIfNull(routes);
        var pending = new Dictionary<(string Opcode, string Variant), T>();
        foreach (var registration in routes)
        {
            ArgumentNullException.ThrowIfNull(registration);
            var (opcode, variant, implementation) = unpack(registration);
            ValidateRoute(opcode, variant);
            ArgumentNullException.ThrowIfNull(implementation);
            if (!pending.TryAdd((opcode, variant), implementation))
                throw new ArgumentException($"Package '{packageId}' repeats '{opcode}'/'{variant}'.", nameof(routes));
        }
        if (pending.Count == 0)
            throw new ArgumentException("A package must contain at least one route.", nameof(routes));

        lock (_sync)
        {
            EnsureOpen();
            if (_packages.Contains(packageId))
                throw new InvalidOperationException($"Package '{packageId}' is already registered.");
            // Check the full batch before publishing its ID or any route. A rejected package can be retried.
            foreach (var (opcode, variant) in pending.Keys)
                if (_routes.ContainsKey((opcode, variant)))
                    throw Conflict(opcode, variant);
            foreach (var (key, implementation) in pending) _routes.Add(key, implementation);
            _packages.Add(packageId);
        }
    }

    internal bool HasRoute(string opcode, string variant)
    {
        ValidateRoute(opcode, variant);
        if (_frozen) return Find(opcode, variant) is not null;
        lock (_sync) return Find(opcode, variant) is not null;
    }

    internal bool HasRoutes()
    {
        Freeze();
        return _routes.Count > 0;
    }

    internal T? Resolve(string opcode, string variant)
    {
        Freeze();
        return Find(opcode, variant);
    }

    private T? Find(string opcode, string variant) =>
        _routes.GetValueOrDefault((opcode, variant))
        ?? (variant.Length == 0 ? null : _routes.GetValueOrDefault((opcode, string.Empty)));

    private void Freeze()
    {
        if (_frozen) return;
        // Publish only after any in-progress registration finishes. No writer can mutate the table after this.
        lock (_sync) _frozen = true;
    }

    private void EnsureOpen()
    {
        if (_frozen) throw new InvalidOperationException(freezeMessage);
    }

    private InvalidOperationException Conflict(string opcode, string variant) =>
        new($"A {routeKind} is already registered for '{opcode}'/'{variant}'.");

    private static void ValidateRoute(string opcode, string variant)
    {
        ValidateId(opcode, nameof(opcode), allowEmpty: false);
        ValidateId(variant, nameof(variant), allowEmpty: true);
    }

    private static void ValidateId(string value, string name, bool allowEmpty)
    {
        ArgumentNullException.ThrowIfNull(value, name);
        if ((!allowEmpty && string.IsNullOrWhiteSpace(value)) || value.Any(character => character > 0x7f))
            throw new ArgumentException("Expected an ASCII identifier. Only the variant may be empty.", name);
    }
}
