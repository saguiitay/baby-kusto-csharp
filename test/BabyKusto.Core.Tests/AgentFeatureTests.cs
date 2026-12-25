// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Diagnostics;
using BabyKusto.Core;
using BabyKusto.Core.Evaluation;
using BabyKusto.Core.Extensions;
using FluentAssertions;
using Xunit;

namespace KustoExecutionEngine.Core.Tests
{
    public class AgentFeatureTests
    {
        [Fact]
        public void ArgExtrema_EmptyUngroupedInputReturnsNullsAndZeroDistinct()
        {
            Test(@"
datatable(n:long, v:long) [1,2] | where n < 0
| summarize arg_min(n,*), users=count_distinct(v), p=percentile(v,90)
", @"
n:long; v:long; users:long; p:long
------------------
(null); (null); 0; (null)
");
        }

        [Fact]
        public void ArgExtrema_PreserveWinningRowsAcrossGroupsTiesAndNulls()
        {
            Test(@"
datatable(g:string,n:long,s:string) [
 'a',long(null),'skip', 'b',long(null),'only', 'a',2,'two', 'a',1,'one', 'a',2,'tie']
| summarize arg_max(n,s), arg_min(n,s), total=count() by g
", @"
g:string; n:long; s:string; n1:long; s1:string; total:long
------------------
a; 2; two; 1; one; 4
b; (null); only; (null); only; 1
");
        }

        [Fact]
        public void ArgExtrema_WildcardAndCalculatedValuesFollowAnalyzerSchema()
        {
            Test(@"
datatable(g:string,n:long,s:string) ['a',1,'z', 'a',3,'b']
| summarize arg_max(n,*) by g
", @"
g:string; n:long; s:string
------------------
a; 3; b
");
            Test(@"
datatable(g:string,n:long,s:string) ['a',1,'z', 'a',3,'b']
| summarize arg_min(s, n+10)
", @"
s:string; min_s_arg1:long
------------------
b; 13
");
        }

        [Fact]
        public void Case_FirstTrueWinsAndNullFallsThrough()
        {
            Test(@"
datatable(n:long) [5, 2, long(null)]
| project bucket=case(n >= 4, 'high', n >= 1, 'low', 'unknown'), v=case(n > 3, n, 0)
", @"
bucket:string; v:long
------------------
high; 5
low; 0
unknown; 0
");
            Test("print v=case(false, 1, bool(null), 2, 3)", @"
v:long
------------------
3
");
        }

        [Fact]
        public void CountDistinct_IgnoresNullsAndDuplicates()
        {
            Test(@"
datatable(n:long,b:bool) [1,true, 1,true, 2,false, long(null),bool(null)]
| summarize numbers=count_distinct(n), booleans=count_distinct(b)
", @"
numbers:long; booleans:long
------------------
2; 2
");
        }

        [Fact]
        public void CaseInsensitiveEquality_MatchesOnlyWholeStrings()
        {
            Test(@"
datatable(s:string) ['Completed', 'completed ', 'not completed', '']
| project eq=s =~ 'COMPLETED', ne=s !~ 'completed', exact=s == 'completed'
", @"
eq:bool; ne:bool; exact:bool
------------------
True; False; False
False; True; False
False; True; False
False; True; False
");
            Test("print eq='A' =~ 'a', ne='a' !~ ' A'", @"
eq:bool; ne:bool
------------------
True; True
");
        }

        [Fact]
        public void In_NotIn_CaseInsensitive_DynamicArrayAndSubquery()
        {
            Test(@"
let allowed = datatable(v: string) [ 'b' ];
datatable(s: string, n: long) [ 'a', 1, 'B', 2, 'c', 3, 'b', long(null) ]
| project s, n,
    inList = s in ('a', 'b'),
    notIn = s !in ('a', 'b'),
    inCi = s in~ ('a', 'b'),
    numIn = n in (1, 3),
    dynIn = s in (dynamic(['c'])),
    subIn = s in (allowed)
", @"
s:string; n:long; inList:bool; notIn:bool; inCi:bool; numIn:bool; dynIn:bool; subIn:bool
------------------
a; 1; True; False; True; True; False; False
B; 2; False; True; True; False; False; False
c; 3; False; True; False; True; True; False
b; (null); True; False; True; False; False; True
");
        }

        [Fact]
        public void Aggregate_OverScalarLet_Works()
        {
            Test(@"
let x = 7;
datatable(g: string) [ 'a', 'a', 'b' ]
| summarize n = count(), v = take_any(x), s = sum(x) by g
", @"
g:string; n:long; v:long; s:long
------------------
a; 2; 7; 14
b; 1; 7; 7
");
        }

        [Fact]
        public void Strcat_AcceptsManyArguments()
        {
            Test(@"
print v = strcat('a', 'b', 'c', 'd', 'e', 'f', 'g', 'h', 1, '-', 2.5)
", @"
v:string
------------------
abcdefgh1-2.5
");
        }

        [Fact]
        public void DatetimeLiterals_WithZoneSuffix_AreUtc()
        {
            Test(@"
datatable(t: datetime) [ datetime(2026-10-01) ]
| project a = t == datetime(2026-10-01T00:00:00Z), b = t == datetime(2026-10-01T02:00:00+02:00), c = t >= datetime(2026-10-01T00:00:00.000Z)
", @"
a:bool; b:bool; c:bool
------------------
True; True; True
");
        }

        [Fact]
        public void Between_NumbersAndDatetimeWithTimespan()
        {
            Test(@"
datatable(n: long, t: datetime) [ 1, datetime(2026-01-01 10:00), 5, datetime(2026-01-01 12:30), long(null), datetime(2026-01-02) ]
| project n, a = n between (1 .. 4), b = n !between (1 .. 4), c = t between (datetime(2026-01-01 09:00) .. 2h)
", @"
n:long; a:bool; b:bool; c:bool
------------------
1; True; False; True
5; False; True; False
(null); (null); (null); False
");
        }

        [Fact]
        public void Has_MatchesWholeTermsOnly()
        {
            Test(@"
datatable(s: string) [ 'Order-42 FAILED', 'order420 ok' ]
| project s, a = s has 'failed', b = s has '42', c = s has_cs 'failed', d = s !has 'order', e = s hasprefix 'ord', f = s has_any ('x', '42'), g = s has_all ('order', 'ok')
", @"
s:string; a:bool; b:bool; c:bool; d:bool; e:bool; f:bool; g:bool
------------------
Order-42 FAILED; True; True; False; False; True; True; False
order420 ok; False; False; False; True; True; False; False
");
        }

        [Fact]
        public void NullAndEmptyChecks_WorkOnAllTypes()
        {
            Test(@"
datatable(s: string, n: long, d: dynamic) [ 'a', 1, dynamic({'x': 1}), '', long(null), dynamic(null) ]
| project a = isnotempty(s), b = isnotnull(n), c = isnotnull(d), d2 = isnull(d), e = isempty(d), f = isnotempty(n)
", @"
a:bool; b:bool; c:bool; d2:bool; e:bool; f:bool
------------------
True; True; True; False; False; True
False; False; False; True; True; False
");
        }

        [Fact]
        public void GetType_Trim_PackAll()
        {
            Test(@"
datatable(s: string, n: long, d: dynamic) [ '--a-b--', 2, dynamic({'k': [1, 2], 'r': 1.5, 't': 'x'}) ]
| project g1 = gettype(n), g2 = gettype(d.k), g3 = gettype(d.r), g4 = gettype(d.t), g5 = gettype(d.nope),
    t1 = trim('-+', s), t2 = trim_start('-', s), t3 = trim_end(@'[-b]', s), p = pack_all()
", @"
g1:string; g2:string; g3:string; g4:string; g5:string; t1:string; t2:string; t3:string; p:dynamic
------------------
long; array; real; string; null; a-b; a-b--; --a; {""s"":""--a-b--"",""n"":2,""d"":{""k"":[1,2],""r"":1.5,""t"":""x""}}
");
        }

        [Fact]
        public void MinMaxString_AndDcountWithAccuracy()
        {
            Test(@"
datatable(s: string, g: long) [ 'pear', 1, 'apple', 1, '', 1, 'zoo', 2 ]
| summarize lo = min(s), hi = max(s), n = dcount(s, 4), m = dcountif(s, g == 1, 2) by g
", @"
g:long; lo:string; hi:string; n:long; m:long
------------------
1; apple; pear; 3; 3
2; zoo; zoo; 1; 0
");
        }

        [Theory]
        [InlineData("datatable(s: string) [ 'a' ] | parse s with x '-' y", "the 'parse' operator", "parse s with x '-' y")]
        [InlineData("datatable(s: string) [ 'a' ] | project x = base64_encode_tostring(s)", "function base64_encode_tostring(string)", "base64_encode_tostring(s)")]
        public void UnsupportedConstructs_AreNamed(string query, string construct, string snippet)
        {
            var engine = new BabyKustoEngine();
            var act = () => engine.Evaluate(query);
            var ex = act.Should().Throw<UnsupportedKqlException>().Which;
            ex.Construct.Should().Be(construct);
            ex.QueryText.Should().Be(snippet);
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
