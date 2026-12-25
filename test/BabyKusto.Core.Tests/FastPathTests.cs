// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Diagnostics;
using System.Linq;
using System.Text.Json.Nodes;
using Kusto.Language.Symbols;
using BabyKusto.Core;
using BabyKusto.Core.Evaluation;
using BabyKusto.Core.Extensions;
using FluentAssertions;
using Xunit;

namespace KustoExecutionEngine.Core.Tests
{
    /// <summary>Covers the typed fast paths, so they keep the semantics of the general paths they bypass.</summary>
    public class FastPathTests
    {
        [Fact]
        public void Top_IncreasingKeysDoNotAllocateACandidatePerInputRow()
        {
            var engine = new BabyKustoEngine();
            var values = Enumerable.Range(0, 50000).Select(i => (long?)i).ToArray();
            engine.AddGlobalTable(new InMemoryTableSource(new TableSymbol("T", new ColumnSymbol("n", ScalarTypes.Long)),
                [Column.Create(ScalarTypes.Long, values)]));
            var result = Assert.IsType<TabularResult>(engine.Evaluate("T | top 3 by n desc"));
            var before = System.GC.GetAllocatedBytesForCurrentThread();
            var chunk = result.Value.GetData().Single();
            var allocated = System.GC.GetAllocatedBytesForCurrentThread() - before;
            ((Column<long?>)chunk.Columns[0]).Span.ToArray().Should().Equal(49999L, 49998L, 49997L);
            allocated.Should().BeLessThan(256 * 1024);
        }

        [Theory]
        [InlineData("sort by n desc nulls first, s asc | take 3")]
        [InlineData("top 3 by n desc nulls first")]
        public void Ranking_StableAcrossChunksWithNullsAndTies(string ranking)
        {
            Test(@"
union (datatable(n:long, s:string, id:long) [ 1,'z',1, 3,'a',2 ]),
      (datatable(n:long, s:string, id:long) [ long(null),'n',3, 3,'a',4, 3,'b',5 ])
| " + ranking + @" | project id", @"
id:long
------------------
3
2
4
");
        }

        [Fact]
        public void MvExpand_LimitDoesNotCloneDiscardedItems()
        {
            var array = new JsonArray(1);
            for (int i = 0; i < 10000; i++) array.Add(new JsonObject { ["n"] = i });
            var engine = new BabyKustoEngine();
            engine.AddGlobalTable(new InMemoryTableSource(new TableSymbol("T", new ColumnSymbol("a", ScalarTypes.Dynamic)),
                [Column.Create(ScalarTypes.Dynamic, new JsonNode[] { array })]));
            var result = Assert.IsType<TabularResult>(engine.Evaluate("T | mv-expand a limit 1"));
            var before = System.GC.GetAllocatedBytesForCurrentThread();
            var chunk = result.Value.GetData().Single();
            var allocated = System.GC.GetAllocatedBytesForCurrentThread() - before;
            chunk.RowCount.Should().Be(1);
            chunk.Columns[0].GetValue(0)!.ToString().Should().Be("1");
            allocated.Should().BeLessThan(256 * 1024);
        }

        [Fact]
        public void Join_MultiKey_KeepsLeftMajorOrderAcrossChunks()
        {
            // The union makes each side arrive in more than one chunk.
            Test(@"
let L = union (datatable(a: string, b: long, l: string) [ 'x', 1, 'l1', 'y', 2, 'l2' ]),
              (datatable(a: string, b: long, l: string) [ 'x', 1, 'l3', 'x', 2, 'l4' ]);
let R = union (datatable(a: string, b: long, r: string) [ 'x', 1, 'r1' ]),
              (datatable(a: string, b: long, r: string) [ 'x', 1, 'r2', 'y', 2, 'r3', 'z', 9, 'r4' ]);
L | join kind=inner R on a, b | project l, r
", @"
l:string; r:string
------------------
l1; r1
l1; r2
l3; r1
l3; r2
l2; r3
");
        }

        [Fact]
        public void Join_OuterKinds_FillUnmatchedSideWithNulls()
        {
            const string tables = @"
let L = datatable(k: long, l: string) [ 1, 'a', 2, 'b', 2, 'c', long(null), 'n' ];
let R = datatable(k: long, r: string) [ 2, 'x', 3, 'y', long(null), 'm' ];
";
            Test(tables + "L | join kind=leftouter R on k | project l, k1, r", @"
l:string; k1:long; r:string
------------------
a; (null); 
b; 2; x
c; 2; x
n; (null); m
");
            Test(tables + "L | join kind=rightouter R on k | project l, k1, r", @"
l:string; k1:long; r:string
------------------
b; 2; x
c; 2; x
; 3; y
n; (null); m
");
            Test(tables + "L | join kind=fullouter R on k | project l, r", @"
l:string; r:string
------------------
a; 
b; x
c; x
n; m
; y
");
            Test(tables + "L | join kind=leftanti R on k | project l", @"
l:string
------------------
a
");
            Test(tables + "L | join kind=rightsemi R on k | project r", @"
r:string
------------------
x
m
");
        }

        [Fact]
        public void Join_EmptySide_ProducesTypedEmptyOrNullColumns()
        {
            Test(@"
let L = datatable(k: string, v: long) [ 'a', 1 ];
let R = datatable(k: string, w: long) [ 'b', 2 ] | where k == 'none';
L | join kind=leftouter R on k
", @"
k:string; v:long; k1:string; w:long
------------------
a; 1; ; (null)
");
        }

        [Fact]
        public void Join_EmptyStringAndNullStringKeysMatch()
        {
            Test(@"
let L = datatable(k: string, v: long) [ '', 1 ];
let R = datatable(k: string, w: long) [ 'x', 2 ] | extend k = tostring(dynamic(null));
L | join kind=inner R on k | project v, w
", @"
v:long; w:long
------------------
1; 2
");
        }

        [Fact]
        public void In_StaticList_TypedColumns()
        {
            Test(@"
datatable(s: string, i: int, d: real) [ 'a', 1, 1.5, 'B', 2, 2.0, '', int(null), real(null) ]
| project s,
    sIn = s in ('a', 'b'),
    sInCi = s in~ ('a', 'b'),
    sNotIn = s !in ('a', ''),
    iIn = i in (2, 3),
    iNotIn = i !in (2),
    dIn = d in (2, 1.5),
    hasAny = s has_any ('b', 'zz'),
    hasAll = s has_all ('a')
", @"
s:string; sIn:bool; sInCi:bool; sNotIn:bool; iIn:bool; iNotIn:bool; dIn:bool; hasAny:bool; hasAll:bool
------------------
a; True; True; False; False; True; True; False; True
B; False; True; True; True; False; True; True; False
; False; False; False; False; True; False; False; False
");
        }

        [Fact]
        public void Between_ConstantBounds_TypedColumns()
        {
            Test(@"
datatable(t: datetime, s: timespan, n: long, r: real)
[
    datetime(2026-01-01), 1h, 5, 0.5,
    datetime(2026-01-03), 3h, 11, 10.0,
    datetime(null), timespan(null), long(null), real(null),
]
| project
    tIn = t between (datetime(2026-01-01) .. 1d),
    tOut = t !between (datetime(2026-01-02) .. datetime(2026-01-05)),
    sIn = s between (1h .. 2h),
    nIn = n between (1 .. 10),
    rIn = r between (0.5 .. 10),
    nullBound = n between (1 .. long(null))
", @"
tIn:bool; tOut:bool; sIn:bool; nIn:bool; rIn:bool; nullBound:bool
------------------
True; True; True; True; True; (null)
False; False; False; False; True; (null)
(null); (null); (null); (null); (null); (null)
");
        }

        [Fact]
        public void StringOperators_CaseSensitiveFormsAreOrdinal()
        {
            // "\u00C5" and "A\u030A" are canonically equivalent: a culture-aware comparison treats them as equal.
            Test("datatable(s: string) [ '\u00C5bc' ] | project a = s startswith_cs 'A\u030A', b = s endswith_cs 'bc', c = s !startswith_cs 'A\u030A', d = s contains 'åB', e = s !endswith 'BC'", @"
a:bool; b:bool; c:bool; d:bool; e:bool
------------------
False; True; True; True; False
");
        }

        [Fact]
        public void Regex_CompiledAndInterpretedConstantPatterns()
        {
            var rows = string.Join(", ", Enumerable.Range(1, 2000).Select(i => $"'a{i}'"));
            Test($@"
datatable(s: string) [ {rows} ]
| where s matches regex @'^a1\d{{3}}$'
| summarize n = count(), x = countif(extract(@'a(\d)', 1, s) == '1')
", @"
n:long; x:long
------------------
1000; 1000
");

            Test(@"
datatable(s: string) [ 'abc', 'q', 'q', 'xyz' ]
| project e = extract('[by]', 0, s)
", @"
e:string
------------------
b


y
");
        }

        [Fact]
        public void ScalarArguments_ReusedAcrossChunksOfDifferentSizes()
        {
            Test(@"
union (datatable(s: string) [ 'a', 'b', 'c' ]), (datatable(s: string) [ 'd' ]), (datatable(s: string) [ 'e', 'f' ])
| project t = strcat(s, '-', 'x'), u = s == 'd'
", @"
t:string; u:bool
------------------
a-x; False
b-x; False
c-x; False
d-x; True
e-x; False
f-x; False
");
        }

        [Fact]
        public void Casts_FromDynamic_ConvertWithoutStringRoundTrip()
        {
            Test(@"
datatable(d: dynamic) [ dynamic(39.51), dynamic('12'), dynamic(' 7.5 '), dynamic(true), dynamic({'a': 1}), dynamic(null), dynamic(3) ]
| project a = todouble(d), b = tolong(d), c = toint(d), e = tobool(d)
", @"
a:real; b:long; c:int; e:bool
------------------
39.51; 39; 39; (null)
12; 12; 12; True
7.5; 7; 7; (null)
(null); (null); (null); True
(null); (null); (null); (null)
(null); (null); (null); (null)
3; 3; 3; True
");
        }

        [Fact]
        public void Casts_NumericAndImplicit_AreTyped()
        {
            Test(@"
datatable(i: int, l: long, r: real) [ 1, 2, 0.5, int(null), long(null), real(null), 3, 4, -2.7 ]
| project x = l * r, y = i + l, s = strcat(l, '|', r, '|', i), t = tolong(r), u = todouble(l), v = tolong(i)
", @"
x:real; y:long; s:string; t:long; u:real; v:long
------------------
1; 3; 2|0.5|1; 0; 2; 1
(null); (null); ||; (null); (null); (null)
-10.8; 7; 4|-2.7|3; -2; 4; 3
");
        }

        private static void Test(string query, string expectedOutput)
        {
            var engine = new BabyKustoEngine();
            var result = (TabularResult?)engine.Evaluate(query);
            Debug.Assert(result != null);
            var stringified = result.Value.DumpToString();

            var canonicalOutput = stringified.Trim().Replace("\r\n", "\n");
            var canonicalExpectedOutput = expectedOutput.Trim().Replace("\r\n", "\n");

            canonicalOutput.Should().Be(canonicalExpectedOutput);
        }
    }
}
