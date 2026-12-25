using Tisilia.Contract;
using Tisilia.Documents;
using Tisilia.Generator.Validation;

namespace Tisilia.Generator.Closure;

/// <summary>
/// Collects everything an operation set reaches (types, wires, codecs, bindings, projections,
/// equivalences, profiles, result adapters, binders, modules) to a fixed point and produces the sorted
/// <c>tisilia.closure-record</c> input. Unreached definitions are never included.
/// </summary>
public sealed class ContractClosure
{
    private readonly ContractIndex _index;
    private readonly SortedSet<(RegistryName Registry, string Id)> _refs = new(RegistryRefComparer.Instance);
    private readonly SortedSet<string> _equivalenceIds = new(StringComparer.Ordinal);
    private readonly SortedSet<string> _profileIds = new(StringComparer.Ordinal);
    private readonly SortedSet<string> _bindingIds = new(StringComparer.Ordinal);
    private readonly SortedSet<string> _moduleIds = new(StringComparer.Ordinal);
    private readonly SortedSet<ClosureCapability> _capabilities = [];
    private readonly SortedSet<string> _jsonCodecIds = new(StringComparer.Ordinal);
    private readonly HashSet<(string CodecId, WireDirection Direction)> _jsonCodecs = [];
    private readonly SortedDictionary<string, SortedSet<string>> _jsonKeyProfileIds = new(StringComparer.Ordinal);
    private readonly HashSet<(string TypeId, string? ProfileId, WireDirection Direction)> _jsonTypes = [];

    private ContractClosure(ContractIndex index) => _index = index;

    public static ContractClosure Compute(ContractIndex index, IEnumerable<string> operationIds)
    {
        var closure = new ContractClosure(index);
        foreach (var id in operationIds)
        {
            closure.VisitOperation(id);
        }

        closure.CloseModules();
        return closure;
    }

    public IReadOnlySet<(RegistryName Registry, string Id)> RegistryRefs => _refs;
    public IReadOnlySet<string> EquivalenceIds => _equivalenceIds;
    public IReadOnlySet<string> ProfileIds => _profileIds;
    public IReadOnlySet<string> BindingIds => _bindingIds;
    public IReadOnlySet<string> ModuleIds => _moduleIds;
    public IReadOnlySet<ClosureCapability> Capabilities => _capabilities;

    /// <summary>
    /// Codecs that read or write JSON somewhere in the closure: request and response bodies, JSON event data, and everything they
    /// contain. A codec reached only from route, query or header parameters, form fields or text bodies travels through a binder or
    /// as plain text, never through the server's JSON converters. This set is not part of the closure record.
    /// </summary>
    public IReadOnlySet<string> JsonCodecIds => _jsonCodecIds;

    /// <summary>Whether a JSON body of the closure has the codec in this direction; a codec can have a capability that no body asks for.</summary>
    internal bool HasJson(string codecId, WireDirection direction) => _jsonCodecs.Contains((codecId, direction));

    /// <summary>
    /// The profiles whose JSON carries the codec as a dictionary key, in ordinal order. A codec that is never a map key never meets
    /// the server's property-name converter, whatever key capability it has. This is not part of the closure record.
    /// </summary>
    public IReadOnlyCollection<string> JsonKeyProfileIds(string codecId) => _jsonKeyProfileIds.TryGetValue(codecId, out var profileIds) ? profileIds : [];

    public IEnumerable<string> OperationIds => _refs.Where(r => r.Registry == RegistryName.Operations).Select(r => r.Id);

    /// <summary>Builds the exact hash input. Module artifacts and application artifacts are supplied by the caller (built before/after the contract respectively).</summary>
    public ClosureRecord ToRecord(string semanticHash, IReadOnlyList<IdentifiedArtifact> moduleArtifacts, IReadOnlyList<Artifact> applicationArtifacts, RuntimeMatrix matrix, IReadOnlyList<NameValue> context, Limits limits)
    {
        return new ClosureRecord
        {
            Format = TisiliaJson.Formats.ClosureRecord,
            Version = TisiliaJson.DraftVersion,
            SemanticHash = semanticHash,
            OperationIds = OperationIds.OrderBy(x => x, StringComparer.Ordinal).ToList(),
            Capabilities = _capabilities.OrderBy(c => c.ToString(), StringComparer.Ordinal).ToList(),
            EquivalenceIds = _equivalenceIds.ToList(),
            RegistryRefs = _refs.Select(r => new RegistryRef { Registry = r.Registry, Id = r.Id }).ToList(),
            ProfileFingerprints = _profileIds.Select(id => new ProfileFingerprintEntry { Id = id, Fingerprint = _index.Profiles[id].Fingerprint }).ToList(),
            BindingSettings = _bindingIds.Select(id => new BindingSettingsEntry { Id = id, SettingsDigest = _index.Bindings[id].SettingsDigest }).ToList(),
            ModuleArtifacts = moduleArtifacts
                .Where(a => _moduleIds.Contains(a.ModuleId))
                .OrderBy(a => a.ModuleId, StringComparer.Ordinal).ThenBy(a => a.Artifact.Target).ThenBy(a => a.Artifact.Path, StringComparer.Ordinal)
                .ToList(),
            ApplicationArtifacts = applicationArtifacts.OrderBy(a => a.Target).ThenBy(a => a.Path, StringComparer.Ordinal).ToList(),
            Abi = TisiliaJson.DraftVersion,
            Matrix = matrix,
            Context = context.OrderBy(c => c.Name, StringComparer.Ordinal).ToList(),
            Limits = limits,
        };
    }

    /// <summary>Module artifacts of every reached module, taken from the contract's own module declarations.</summary>
    public IReadOnlyList<IdentifiedArtifact> DeclaredModuleArtifacts()
        => _moduleIds.SelectMany(id => _index.Modules[id].Artifacts.Select(a => new IdentifiedArtifact { ModuleId = id, Artifact = a })).ToList();

    /// <summary>
    /// The reached modules of which <paramref name="observed"/> has other files than the contract declares, in ordinal order. The
    /// contract's semantic hash leaves these files out, so a run with the contract's hash, or the evidence of one, is compared by
    /// them as well. A file is told by its target and digest: its path can differ between two builds of the same code
    /// (<c>bin/Debug</c>, <c>bin/Release</c>).
    /// </summary>
    public IReadOnlyList<string> ModulesWithOtherFiles(IEnumerable<IdentifiedArtifact> observed)
    {
        var files = observed.ToLookup(a => a.ModuleId, a => (a.Artifact.Target, a.Artifact.Digest), StringComparer.Ordinal);
        return _moduleIds.Where(id => !_index.Modules[id].Artifacts.Select(a => (a.Target, a.Digest)).Order().SequenceEqual(files[id].Order())).ToList();
    }

    private void VisitOperation(string id)
    {
        if (!_index.Operations.TryGetValue(id, out var op) || !_refs.Add((RegistryName.Operations, id)))
        {
            return;
        }

        foreach (var p in op.Parameters)
        {
            _capabilities.Add(ClosureCapability.Binder);
            VisitBinder(p.BinderId);
            VisitUse(p.Use, null);
        }

        if (op.RequestBody is JsonRequestBody body)
        {
            _capabilities.Add(ClosureCapability.Request);
            VisitProfile(body.ProfileId);
            VisitUse(body.Use, WireDirection.ServerRead);
            CollectJson(body.Use, body.ProfileId, WireDirection.ServerRead);
        }

        // an XML body reaches its XML codecs and wires; the conformance runner does not observe XML, so they are not JSON codecs
        if (op.RequestBody is XmlRequestBody xmlBody)
        {
            _capabilities.Add(ClosureCapability.Request);
            VisitUse(xmlBody.Use, WireDirection.ServerRead);
        }

        if (op.RequestBody is FormRequestBody form)
        {
            foreach (var field in FormField.Descendants(form.Fields))
            {
                if (field.Use is not null) { VisitUse(field.Use, null); }
                if (field.GrammarId is not null) { VisitBinding(field.GrammarId); }
            }
        }
        foreach (var r in op.Responses)
        {
            _capabilities.Add(ClosureCapability.Result);
            VisitResultAdapter(r.ResultAdapterId);
            if (r.Hydration == Hydration.BrowserSafe)
            {
                _capabilities.Add(ClosureCapability.Hydration);
            }

            switch (r.Body)
            {
                case SseResponseBody sse:
                    _capabilities.Add(ClosureCapability.Response);
                    if (sse.ProfileId is not null) { VisitProfile(sse.ProfileId); }
                    VisitUse(sse.Use, sse.DataFormat == "json" ? WireDirection.ServerWrite : null);
                    if (sse.DataFormat == "json") { CollectJson(sse.Use, sse.ProfileId, WireDirection.ServerWrite); }
                    break;
                case JsonResponseBody json:
                    _capabilities.Add(ClosureCapability.Response);
                    VisitProfile(json.ProfileId);
                    VisitUse(json.Use, WireDirection.ServerWrite);
                    CollectJson(json.Use, json.ProfileId, WireDirection.ServerWrite);
                    break;
                case TextResponseBody text:
                    _capabilities.Add(ClosureCapability.Response);
                    VisitUse(text.Use, null);
                    break;
                case XmlResponseBody xml:
                    _capabilities.Add(ClosureCapability.Response);
                    VisitUse(xml.Use, WireDirection.ServerWrite);
                    break;
                case NoResponseBody:
                case BinaryResponseBody:
                    break; // no JSON codec/profile dependency; HTTP transfer is not codec evidence
                default:
                    throw new InvalidOperationException("Unknown response body kind");
            }
        }

        foreach (var b in op.PipelineBindingIds)
        {
            VisitBinding(b);
        }

        VisitBinding(op.Security.AuthPolicyId);
        VisitBinding(op.Security.CsrfPolicyId);
    }

    private void VisitUse(TypeUse use, WireDirection? direction)
    {
        VisitType(use.TypeId);
        VisitCodec(use.CodecId, direction);
    }

    /// <summary>
    /// Adds a JSON root's codec, the codecs it depends on and the codecs of everything its type contains to <see cref="JsonCodecIds"/>,
    /// and the codecs of its dictionary keys to <see cref="JsonKeyProfileIds"/> under the profile that writes them.
    /// </summary>
    private void CollectJson(TypeUse use, string? profileId, WireDirection direction)
    {
        CollectJsonCodec(use.CodecId, direction);
        if (!_index.Types.TryGetValue(use.TypeId, out var model) || !_jsonTypes.Add((use.TypeId, profileId, direction)))
        {
            return;
        }

        if (model.Shape is MapShape keyed && profileId is not null)
        {
            CollectKeyCodec(keyed.Key.CodecId, profileId);
        }

        var children = model.Shape switch
        {
            ObjectShape obj => obj.Properties.Select(p => p.Use).Concat(obj.Extension is CaptureExtension capture ? [capture.Value] : []),
            ArrayShape arr => [arr.Element],
            MapShape map => [map.Key, map.Value],
            BrandShape brand => [brand.Base],
            UnionShape union => union.Variants.Select(v => v.Use),
            _ => Enumerable.Empty<TypeUse>(),
        };
        foreach (var child in children)
        {
            CollectJson(child, profileId, direction);
        }
    }

    private void CollectJsonCodec(string id, WireDirection direction)
    {
        _jsonCodecIds.Add(id);
        if (_jsonCodecs.Add((id, direction)) && _index.Codecs.TryGetValue(id, out var codec))
        {
            foreach (var dep in codec.Dependencies)
            {
                CollectJsonCodec(dep, direction);
            }
        }
    }

    /// <summary>A map key codec and the codecs it is built on (a brand's key goes through its base's key capability).</summary>
    private void CollectKeyCodec(string id, string profileId)
    {
        if (!_jsonKeyProfileIds.TryGetValue(id, out var profileIds))
        {
            profileIds = new SortedSet<string>(StringComparer.Ordinal);
            _jsonKeyProfileIds[id] = profileIds;
        }

        if (profileIds.Add(profileId) && _index.Codecs.TryGetValue(id, out var codec))
        {
            foreach (var dep in codec.Dependencies)
            {
                CollectKeyCodec(dep, profileId);
            }
        }
    }

    private void VisitType(string id)
    {
        if (!_index.Types.TryGetValue(id, out var model) || !_refs.Add((RegistryName.Types, id)))
        {
            return;
        }

        switch (model.Shape)
        {
            case ObjectShape obj:
                foreach (var p in obj.Properties)
                {
                    VisitUse(p.Use, null);
                }

                if (obj.Extension is CaptureExtension capture)
                {
                    VisitUse(capture.Value, null);
                }

                break;
            case ArrayShape arr:
                VisitUse(arr.Element, null);
                break;
            case MapShape map:
                VisitUse(map.Key, null);
                VisitUse(map.Value, null);
                VisitComparer(map.ComparerId);
                break;
            case BrandShape brand:
                VisitUse(brand.Base, null);
                break;
            case UnionShape union:
                foreach (var v in union.Variants)
                {
                    VisitUse(v.Use, null);
                }

                break;
        }
    }

    private void VisitCodec(string id, WireDirection? direction)
    {
        if (!_index.Codecs.TryGetValue(id, out var codec))
        {
            return;
        }

        var added = _refs.Add((RegistryName.Codecs, id));
        VisitBinding(codec.BindingId);
        VisitImpl(codec.ValidateDomain);
        foreach (var profileId in codec.ProfileIds)
        {
            VisitProfile(profileId);
        }

        var caps = codec.Capabilities;
        if (caps.Request is { } req && direction is null or WireDirection.ServerRead)
        {
            VisitWire(req.Wire.WireId);
            VisitImpl(req.Implementation);
            VisitEquivalence(req.EquivalenceId);
            VisitBinding(req.DomainRuleId);
        }

        if (caps.Response is { } res && direction is null or WireDirection.ServerWrite)
        {
            VisitWire(res.Wire.WireId);
            VisitImpl(res.Implementation);
            VisitEquivalence(res.EquivalenceId);
            VisitBinding(res.DomainRuleId);
        }

        if (caps.RequestKey is { } rk)
        {
            _capabilities.Add(ClosureCapability.RequestKey);
            VisitImpl(rk.Implementation);
            VisitEquivalence(rk.EquivalenceId);
            VisitBinding(rk.GrammarId);
        }

        if (caps.ResponseKey is { } sk)
        {
            _capabilities.Add(ClosureCapability.ResponseKey);
            VisitImpl(sk.Implementation);
            VisitEquivalence(sk.EquivalenceId);
            VisitBinding(sk.GrammarId);
        }

        if (caps.RequestInput is { } input)
        {
            _capabilities.Add(ClosureCapability.RequestInput);
            VisitImpl(input.Implementation);
            VisitBinding(input.EditorId);
        }

        if (added)
        {
            foreach (var dep in codec.Dependencies)
            {
                VisitCodec(dep, null);
            }
        }
    }

    private void VisitWire(string id)
    {
        if (!_index.Wires.TryGetValue(id, out var wire) || !_refs.Add((RegistryName.Wires, id)))
        {
            return;
        }

        switch (wire.Shape)
        {
            case StringWire s:
                VisitBinding(s.GrammarId);
                break;
            case NumberWire n:
                VisitBinding(n.GrammarId);
                break;
            case ArrayWire a:
                VisitWire(a.Element.WireId);
                break;
            case ObjectWire o:
                VisitBinding(o.DuplicatePolicyId);
                VisitBinding(o.NameMatchingId);
                foreach (var p in o.Properties)
                {
                    VisitWire(p.Wire.WireId);
                }

                if (o.Additional is CaptureAdditional c)
                {
                    VisitWire(c.Wire.WireId);
                }

                break;
            case TokenUnionWire tu:
                foreach (var b in tu.Branches)
                {
                    VisitWire(b.Wire.WireId);
                }

                break;
            case TaggedUnionWire tg:
                foreach (var v in tg.Variants)
                {
                    VisitWire(v.Wire.WireId);
                }

                break;
            case XmlTextWire text:
                VisitBinding(text.GrammarId);
                break;
            case XmlElementWire element:
                foreach (var member in element.Attributes.Concat(element.Elements).Concat(element.Text is null ? [] : [element.Text]))
                {
                    VisitWire(member.Wire.WireId);
                }

                break;
            case XmlItemsWire items:
                VisitWire(items.Item.Wire.WireId);
                break;
        }
    }

    private void VisitEquivalence(string id)
    {
        if (!_index.Equivalences.TryGetValue(id, out var eq) || !_refs.Add((RegistryName.Equivalences, id)))
        {
            return;
        }

        _equivalenceIds.Add(id);
        if (eq.Scope == EquivalenceScope.RoundTrip)
        {
            _capabilities.Add(ClosureCapability.RoundTrip);
        }

        VisitType(eq.DomainTypeId);
        VisitBinding(eq.DomainRuleId);
        VisitBinding(eq.NormalizationId);
        VisitImpl(eq.DotnetOracle);
        VisitImpl(eq.TypescriptOracle);
        if (eq.ProjectionId is not null)
        {
            VisitProjection(eq.ProjectionId);
        }
    }

    private void VisitProjection(string id)
    {
        if (!_index.Projections.TryGetValue(id, out var pr) || !_refs.Add((RegistryName.Projections, id)))
        {
            return;
        }

        VisitType(pr.SourceTypeId);
        VisitType(pr.TargetTypeId);
        VisitImpl(pr.DotnetImplementation);
        VisitImpl(pr.TypescriptImplementation);
    }

    private void VisitComparer(string id)
    {
        if (!_index.Comparers.TryGetValue(id, out var c) || !_refs.Add((RegistryName.Comparers, id)))
        {
            return;
        }

        VisitBinding(c.BindingId);
        VisitEquivalence(c.EquivalenceId);
    }

    private void VisitBinder(string id)
    {
        if (!_index.Binders.TryGetValue(id, out var b) || !_refs.Add((RegistryName.Binders, id)))
        {
            return;
        }

        VisitBinding(b.BindingId);
        VisitType(b.TypeId);
        VisitImpl(b.Implementation);
        VisitBinding(b.GrammarId);
        VisitBinding(b.NormalizationId);
        VisitBinding(b.ServerAcceptanceId);
    }

    private void VisitResultAdapter(string id)
    {
        if (!_index.ResultAdapters.TryGetValue(id, out var r) || !_refs.Add((RegistryName.ResultAdapters, id)))
        {
            return;
        }

        VisitBinding(r.BindingId);
        VisitImpl(r.Implementation);
        foreach (var p in r.ProfileIds)
        {
            VisitProfile(p);
        }
    }

    private void VisitProfile(string id)
    {
        if (!_index.Profiles.TryGetValue(id, out var p) || !_refs.Add((RegistryName.Profiles, id)))
        {
            return;
        }

        _profileIds.Add(id);
        VisitBinding(p.Options.PropertyNamingPolicyId);
        VisitBinding(p.Options.DictionaryKeyPolicyId);
        VisitBinding(p.Options.EncoderId);
        foreach (var r in p.Options.ResolverIds)
        {
            VisitBinding(r);
        }

        foreach (var c in p.Options.ConverterBindingIds)
        {
            VisitBinding(c);
        }

        foreach (var b in p.Behaviors)
        {
            VisitImpl(b.Implementation);
            if (b.ProjectionId is not null)
            {
                VisitProjection(b.ProjectionId);
            }
        }

        foreach (var s in p.Scopes)
        {
            if (s.ReadCodecId is not null)
            {
                VisitCodec(s.ReadCodecId, WireDirection.ServerRead);
            }

            if (s.WriteCodecId is not null)
            {
                VisitCodec(s.WriteCodecId, WireDirection.ServerWrite);
            }
        }
    }

    private void VisitBinding(string id)
    {
        // builtin ids are fixed by the builtin set already bound to the contract; only contract bindings enter the closure
        if (!_index.Bindings.TryGetValue(id, out var b) || !_refs.Add((RegistryName.Bindings, id)))
        {
            return;
        }

        _bindingIds.Add(id);
        VisitImpl(b.Implementation);
        foreach (var dep in b.DependencyIds)
        {
            VisitBinding(dep);
        }
    }

    private void VisitImpl(Impl impl)
    {
        if (impl is ModuleImpl m)
        {
            VisitModule(m.ModuleId);
        }
    }

    private void VisitModule(string id)
    {
        if (!_index.Modules.TryGetValue(id, out var module) || !_refs.Add((RegistryName.Modules, id)))
        {
            return;
        }

        _moduleIds.Add(id);
        foreach (var dep in module.DependencyIds)
        {
            VisitModule(dep);
        }
    }

    private void CloseModules()
    {
        // module dependency cycles are finite sets; already handled by the visited set
    }

    private sealed class RegistryRefComparer : IComparer<(RegistryName Registry, string Id)>
    {
        public static RegistryRefComparer Instance { get; } = new();

        public int Compare((RegistryName Registry, string Id) x, (RegistryName Registry, string Id) y)
        {
            var c = string.CompareOrdinal(RegistryText(x.Registry), RegistryText(y.Registry));
            return c != 0 ? c : string.CompareOrdinal(x.Id, y.Id);
        }

        private static string RegistryText(RegistryName r) => r switch
        {
            RegistryName.ResultAdapters => "resultAdapters",
            _ => r.ToString().ToLowerInvariant(),
        };
    }
}
