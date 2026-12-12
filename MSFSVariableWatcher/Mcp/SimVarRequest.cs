using System.Globalization;

namespace MSFSVariableWatcher.Mcp
{
    /// <summary>A SimVar as an agent asked for it, resolved to what SimConnect needs.</summary>
    public sealed record ResolvedSimVar(SimVarKey Key, SimVarInfo? Info, string? Note);

    /// <summary>
    /// Turns agent input ("GENERAL ENG RPM:1", optional unit, optional index) into a
    /// <see cref="SimVarKey"/>. The unit defaults to the one the catalogue reads it with, so
    /// agents rarely need to know SimConnect unit strings.
    /// </summary>
    public static class SimVarRequest
    {
        public static ResolvedSimVar? Resolve(
            string? name,
            string? unit,
            int? index,
            Func<string, SimVarInfo?> lookup,
            out string? error)
        {
            error = null;
            var text = (name ?? "").Trim();

            // "A:" is how SimVars are written in RPN/calculator code; SimConnect wants it without.
            if (text.StartsWith("A:", StringComparison.OrdinalIgnoreCase))
            {
                text = text.Substring(2).Trim();
            }

            var nameIndex = 0;
            var colon = text.LastIndexOf(':');
            if (colon > 0 && int.TryParse(text.AsSpan(colon + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var parsed))
            {
                nameIndex = parsed;
                text = text.Substring(0, colon).Trim();
            }

            if (text.Length == 0)
            {
                error = "Empty SimVar name.";
                return null;
            }

            if (index is { } explicitIndex)
            {
                if (explicitIndex < 0)
                {
                    error = "Index must be 0 or more.";
                    return null;
                }
                if (nameIndex > 0 && nameIndex != explicitIndex)
                {
                    error = $"Index given twice with different values (':{nameIndex}' and index {explicitIndex}).";
                    return null;
                }
                nameIndex = explicitIndex;
            }

            var info = lookup(text);
            if (info is not null)
            {
                text = info.Name; // canonical spelling/case
            }

            if (info is { IsStruct: true })
            {
                error = $"{text} is a structure (LATLONALT/XYZ/PBH) SimVar, which cannot be read here yet.";
                return null;
            }

            var chosenUnit = string.IsNullOrWhiteSpace(unit) ? info?.Unit : unit.Trim();
            if (string.IsNullOrWhiteSpace(chosenUnit))
            {
                error = $"'{text}' is not in the SimVar catalogue, so a unit is required (e.g. \"number\", \"feet\", \"bool\", \"string\").";
                return null;
            }

            var isString = chosenUnit.Equals("string", StringComparison.OrdinalIgnoreCase);
            var key = new SimVarKey(text, nameIndex, isString ? "" : chosenUnit, isString);

            string? note = null;
            if (info is { IsIndexed: true } && nameIndex == 0)
            {
                note = $"{text} is indexed ({info.Index}); append ':N' (e.g. ':1') to pick one.";
            }

            return new ResolvedSimVar(key, info, note);
        }
    }
}
