using MSFSVariableWatcher.Mcp;

namespace MSFSVariableWatcher.Tests
{
    public class SimVarRequestTests
    {
        private static readonly Dictionary<string, SimVarInfo> Catalog = new(StringComparer.OrdinalIgnoreCase)
        {
            ["PLANE ALTITUDE"] = new SimVarInfo { Name = "PLANE ALTITUDE", Unit = "feet" },
            ["GENERAL ENG RPM"] = new SimVarInfo { Name = "GENERAL ENG RPM", Unit = "rpm", Index = "Engine Index" },
            ["TITLE"] = new SimVarInfo { Name = "TITLE", Unit = "string" },
            ["STRUCT LATLONALT"] = new SimVarInfo { Name = "STRUCT LATLONALT", IsStruct = true },
        };

        private static SimVarInfo? Lookup(string name) => Catalog.TryGetValue(name, out var i) ? i : null;

        private static ResolvedSimVar Ok(string name, string? unit = null, int? index = null)
        {
            var r = SimVarRequest.Resolve(name, unit, index, Lookup, out var error);
            Assert.True(r is not null, error);
            return r!;
        }

        private static string Fails(string? name, string? unit = null, int? index = null)
        {
            Assert.Null(SimVarRequest.Resolve(name, unit, index, Lookup, out var error));
            return error!;
        }

        [Fact]
        public void Unit_defaults_from_catalogue_and_name_is_canonicalised()
        {
            var r = Ok("plane altitude");
            Assert.Equal(new SimVarKey("PLANE ALTITUDE", 0, "feet", false), r.Key);
            Assert.Null(r.Note);
        }

        [Fact]
        public void Explicit_unit_wins()
        {
            Assert.Equal("meters", Ok("PLANE ALTITUDE", "meters").Key.Unit);
        }

        [Fact]
        public void A_prefix_and_index_suffix_are_parsed()
        {
            var key = Ok("A:GENERAL ENG RPM:2").Key;
            Assert.Equal("GENERAL ENG RPM", key.Name);
            Assert.Equal(2, key.Index);
            Assert.Equal("GENERAL ENG RPM:2", key.FullName);
        }

        [Fact]
        public void Index_parameter_works_and_must_agree_with_suffix()
        {
            Assert.Equal(1, Ok("GENERAL ENG RPM", index: 1).Key.Index);
            Assert.Equal(3, Ok("GENERAL ENG RPM:3", index: 3).Key.Index);
            Assert.Contains("twice", Fails("GENERAL ENG RPM:1", index: 2));
            Assert.Contains("0 or more", Fails("GENERAL ENG RPM", index: -1));
        }

        [Fact]
        public void Indexed_without_index_gets_a_note()
        {
            Assert.Contains("indexed", Ok("GENERAL ENG RPM").Note);
        }

        [Fact]
        public void String_simvars_are_detected()
        {
            var key = Ok("TITLE").Key;
            Assert.True(key.IsString);
            Assert.Equal("", key.Unit);

            Assert.True(Ok("ATC ID", "String").Key.IsString);
        }

        [Fact]
        public void Unknown_simvar_needs_a_unit()
        {
            Assert.Contains("unit is required", Fails("MY CUSTOM VAR"));
            Assert.Equal(new SimVarKey("MY CUSTOM VAR", 0, "number", false), Ok("MY CUSTOM VAR", "number").Key);
        }

        [Fact]
        public void Structs_and_empty_names_are_rejected()
        {
            Assert.Contains("structure", Fails("STRUCT LATLONALT"));
            Assert.Contains("Empty", Fails("  "));
            Assert.Contains("Empty", Fails(null));
            Assert.Contains("Empty", Fails("A:"));
        }

        [Fact]
        public void Real_catalogue_resolves_common_simvars()
        {
            var r = SimVarRequest.Resolve("indicated altitude", null, null, SimVarCatalog.Find, out var error);
            Assert.True(r is not null, error);
            Assert.Equal("INDICATED ALTITUDE", r!.Key.Name);
            Assert.False(string.IsNullOrEmpty(r.Key.Unit));
        }
    }
}
