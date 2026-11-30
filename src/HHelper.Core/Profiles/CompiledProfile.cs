using HHelper.Core.Broker;

namespace HHelper.Core.Profiles;

/// <summary>One allowlisted WMI instance.</summary>
public sealed record AllowlistEntry(
    string Feature,
    string BlockName,
    Guid BlockGuid,
    int Instance,
    WmiValueKind Kind,
    WriteRule? Write,
    string? Spec,
    string? Note)
{
    public bool CanWrite => Write is not null;
}

/// <summary>What a profile allows to be written for one instance; always inside <see cref="SafetyRules.CeilingFor"/>.</summary>
public sealed record WriteRule(byte? Mask, IReadOnlySet<byte>? Values, int? Min, int? Max)
{
    public bool AllowsValue(byte value)
        => Mask is null && (Values is not null ? Values.Contains(value) : value >= Min && value <= Max);

    public bool AllowsBits(byte changedBits) => Mask is byte m && (changedBits & ~m) == 0;
}

/// <summary>A validated profile, with the allowlist expanded into a lookup table.</summary>
public sealed class CompiledProfile
{
    private readonly Dictionary<(Guid, int), AllowlistEntry> _byInstance = new();
    private readonly Dictionary<string, List<AllowlistEntry>> _byFeature = new(StringComparer.Ordinal);

    private CompiledProfile(ModelProfile source) => Source = source;

    public ModelProfile Source { get; }
    public string Id => Source.Id;
    public string DisplayName => Source.DisplayName;
    public IReadOnlyCollection<AllowlistEntry> Entries => _byInstance.Values;
    public Guid? EventGuid { get; private set; }
    public IReadOnlyDictionary<byte, string> EventGroupByCode { get; private set; } = new Dictionary<byte, string>();
    public AllowlistEntry? InstanceProbe { get; private set; }

    public AllowlistEntry? Find(Guid guid, int instance)
        => _byInstance.GetValueOrDefault((guid, instance));

    /// <summary>All entries of a feature in instance order (one entry, or a range).</summary>
    public IReadOnlyList<AllowlistEntry> Feature(string feature)
        => _byFeature.TryGetValue(feature, out var list) ? list : [];

    public bool HasFeature(string feature) => _byFeature.ContainsKey(feature);

    private AllowlistEntry Single(string id, string feature, string what)
        => Feature(feature) is { Count: 1 } list
            ? list[0]
            : throw new ProfileException($"Profile '{id}': {what} feature {feature} must be exactly one allowlisted instance.");

    private static WriteRule ParseWrite(string id, AllowlistDefinition a)
    {
        var w = a.Write!;
        var kinds = (w.Mask is not null ? 1 : 0) + (w.Values is not null ? 1 : 0) + (w.Min is not null || w.Max is not null ? 1 : 0);
        if (kinds != 1) throw new ProfileException($"Profile '{id}': feature {a.Feature} write rule needs exactly one of mask, values or min/max.");
        if (w.Mask is { } mask) return new WriteRule(ProfileLoader.ParseByte(mask), null, null, null);
        if (w.Values is { } values) return new WriteRule(null, values.Select(ProfileLoader.ParseByte).ToHashSet(), null, null);
        if (w.Min is not int min || w.Max is not int max || min < 0 || max > 255 || min > max)
            throw new ProfileException($"Profile '{id}': feature {a.Feature} write range is invalid.");
        return new WriteRule(null, null, min, max);
    }

    private static bool WithinCeiling(WriteRule rule, Guid guid, int instance, WmiValueKind kind)
    {
        if (kind != WmiValueKind.U8) return false;
        var c = SafetyRules.CeilingFor(guid, instance);
        if (c is null) return false;
        if (rule.Mask is byte m) return c.Mask is byte cm && (m & ~cm) == 0;
        if (rule.Values is { } v) return c.Values is { } cv && v.All(cv.Contains);
        return c.Min is int cmin && c.Max is int cmax && rule.Min >= cmin && rule.Max <= cmax;
    }

    public static CompiledProfile From(ModelProfile p)
    {
        if (p.Schema != 2) throw new ProfileException($"Profile '{p.Id}': unsupported schema {p.Schema}.");
        if (string.IsNullOrWhiteSpace(p.Id)) throw new ProfileException("Profile has no id.");
        if (p.Match.BaseBoardProduct.Count == 0) throw new ProfileException($"Profile '{p.Id}': no match rule; a profile must name the boards it was specified for.");

        var blocks = new Dictionary<string, (Guid Guid, int Count, WmiValueKind Kind)>(StringComparer.Ordinal);
        foreach (var (name, def) in p.Blocks)
        {
            if (!Guid.TryParse(def.Guid, out var guid)) throw new ProfileException($"Profile '{p.Id}': block {name} has an invalid GUID.");
            if (SafetyRules.IsForbiddenGuid(guid)) throw new ProfileException($"Profile '{p.Id}': block {name} uses a GUID H-Helper must never open.");
            var kind = def.ValueType.ToLowerInvariant() switch
            {
                "u8" => WmiValueKind.U8,
                "s16" => WmiValueKind.S16,
                _ => throw new ProfileException($"Profile '{p.Id}': block {name} has unknown value type '{def.ValueType}'."),
            };
            if (def.Instances <= 0) throw new ProfileException($"Profile '{p.Id}': block {name} has no instances.");
            blocks[name] = (guid, def.Instances, kind);
        }

        var compiled = new CompiledProfile(p);
        foreach (var a in p.Allowlist)
        {
            if (!blocks.TryGetValue(a.Block, out var block))
                throw new ProfileException($"Profile '{p.Id}': feature {a.Feature} names unknown block {a.Block}.");

            int first, last;
            if (a.Instance is int single && a.Range is null) { first = last = single; }
            else if (a.Instance is null && a.Range is { Length: 2 } r) { first = r[0]; last = r[1]; }
            else throw new ProfileException($"Profile '{p.Id}': feature {a.Feature} needs exactly one of 'instance' or a two-element 'range'.");

            if (first < 0 || last < first || last >= block.Count)
                throw new ProfileException($"Profile '{p.Id}': feature {a.Feature} instance range {first}..{last} is outside block {a.Block} (0..{block.Count - 1}).");

            var rule = a.Write is null ? null : ParseWrite(p.Id, a);
            var list = new List<AllowlistEntry>();
            for (var n = first; n <= last; n++)
            {
                if (SafetyRules.IsForbiddenInstance(block.Guid, n))
                    throw new ProfileException($"Profile '{p.Id}': feature {a.Feature} includes {a.Block} instance {n}, which must never be accessed.");
                if (rule is not null && !WithinCeiling(rule, block.Guid, n, block.Kind))
                    throw new ProfileException($"Profile '{p.Id}': feature {a.Feature} allows writes to {a.Block} instance {n} beyond the write ceiling.");
                var entry = new AllowlistEntry(a.Feature, a.Block, block.Guid, n, block.Kind, rule, a.Spec, a.Note);
                if (!compiled._byInstance.TryAdd((block.Guid, n), entry))
                    throw new ProfileException($"Profile '{p.Id}': {a.Block} instance {n} is listed twice.");
                list.Add(entry);
            }
            if (!compiled._byFeature.TryAdd(a.Feature, list))
                throw new ProfileException($"Profile '{p.Id}': feature {a.Feature} is listed twice.");
        }

        if (p.InstanceProbe is { } probe)
        {
            if (!blocks.TryGetValue(probe.Block, out var pb)) throw new ProfileException($"Profile '{p.Id}': instance probe names unknown block.");
            compiled.InstanceProbe = compiled.Find(pb.Guid, probe.Instance)
                ?? throw new ProfileException($"Profile '{p.Id}': instance probe must itself be allowlisted.");
        }

        if (p.Events is { } ev)
        {
            if (!Guid.TryParse(ev.Guid, out var evGuid)) throw new ProfileException($"Profile '{p.Id}': event GUID is invalid.");
            compiled.EventGuid = evGuid;
            var map = new Dictionary<byte, string>();
            foreach (var (group, def) in ev.Groups)
            {
                foreach (var feature in def.Refresh)
                    if (!compiled.HasFeature(feature)) throw new ProfileException($"Profile '{p.Id}': event group {group} refreshes unknown feature {feature}.");
                foreach (var code in def.Codes)
                    if (!map.TryAdd(ProfileLoader.ParseByte(code), group)) throw new ProfileException($"Profile '{p.Id}': event code {code} is in two groups.");
            }
            compiled.EventGroupByCode = map;
        }

        if (p.FanCurves is { } fc)
        {
            foreach (var (fan, def) in fc.Fans)
            {
                var t = compiled.Feature(def.Thresholds);
                var s = compiled.Feature(def.Speeds);
                if (t.Count == 0 || s.Count != t.Count)
                    throw new ProfileException($"Profile '{p.Id}': fan {fan} needs as many writable speed points as thresholds.");
                if (t.Any(e => e.CanWrite))
                    throw new ProfileException($"Profile '{p.Id}': fan {fan} thresholds must be read-only.");
                if (s.Any(e => e.Write is not { Min: not null, Max: not null } || e.Kind != WmiValueKind.U8))
                    throw new ProfileException($"Profile '{p.Id}': fan {fan} speed points must be u8 with a min/max write rule.");
                if (def.SpeedLast is { } last && (compiled.Feature(last) is not { Count: 1 } l || l[0].CanWrite))
                    throw new ProfileException($"Profile '{p.Id}': fan {fan} seventh point must be one read-only instance.");
            }
        }

        if (p.Performance is { } perf)
        {
            var e = compiled.Single(p.Id, perf.Feature, "performance");
            foreach (var (name, value) in perf.Modes)
                if (!(e.Write?.AllowsValue(ProfileLoader.ParseByte(value)) ?? false))
                    throw new ProfileException($"Profile '{p.Id}': performance mode {name} is not an allowed value.");
        }

        if (p.FanMode is { } fm)
        {
            var e = compiled.Single(p.Id, fm.Feature, "fan mode");
            var bits = (byte)((1 << fm.AdvancedBit) | (1 << fm.AutoClearBit) | (1 << fm.SilentBit));
            if (!(e.Write?.AllowsBits(bits) ?? false))
                throw new ProfileException($"Profile '{p.Id}': fan mode bits are outside the write mask.");
        }

        foreach (var (name, bf) in new[] { ("webcam", p.Webcam), ("forced discharge", p.ForcedDischarge) })
        {
            if (bf is null) continue;
            var e = compiled.Single(p.Id, bf.Feature, name);
            if (bf.Bit is < 0 or > 7 || !(e.Write?.AllowsBits((byte)(1 << bf.Bit)) ?? false))
                throw new ProfileException($"Profile '{p.Id}': {name} bit is outside the write mask.");
            if (bf.SupportedFeature is { } sf && compiled.Single(p.Id, sf, name).CanWrite)
                throw new ProfileException($"Profile '{p.Id}': {name} support flag must be read-only.");
        }

        return compiled;
    }
}
