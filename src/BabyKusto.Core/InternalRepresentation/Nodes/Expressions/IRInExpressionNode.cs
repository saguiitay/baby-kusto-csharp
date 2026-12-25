// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using Kusto.Language.Symbols;

namespace BabyKusto.Core.InternalRepresentation
{
    internal enum InMatchMode
    {
        Equal,
        EqualIgnoreCase,
        HasAny,
        HasAll,
    }

    /// <summary>
    /// <c>x in (...)</c>, <c>in~</c>, <c>!in</c>, <c>!in~</c>, <c>has_any</c> and <c>has_all</c>. Values may be scalars,
    /// dynamic arrays (expanded) or a tabular subquery (its first column).
    /// </summary>
    internal class IRInExpressionNode : IRExpressionNode
    {
        public IRInExpressionNode(IRExpressionNode left, IRListNode<IRExpressionNode> values, InMatchMode mode, bool negated, TypeSymbol resultType)
            : base(resultType, GetKind(left, values))
        {
            Left = left ?? throw new ArgumentNullException(nameof(left));
            Values = values ?? throw new ArgumentNullException(nameof(values));
            Mode = mode;
            Negated = negated;
        }

        public IRExpressionNode Left { get; }
        public IRListNode<IRExpressionNode> Values { get; }
        public InMatchMode Mode { get; }
        public bool Negated { get; }

        public override int ChildCount => 2;
        public override IRNode GetChild(int index) =>
            index switch
            {
                0 => Left,
                1 => Values,
                _ => throw new ArgumentOutOfRangeException(nameof(index)),
            };

        public override TResult? Accept<TResult, TContext>(IRNodeVisitor<TResult, TContext> visitor, TContext context)
            where TResult : class
        {
            return visitor.VisitInExpression(this, context);
        }

        public override string ToString() => $"InExpression({Mode}{(Negated ? ", negated" : string.Empty)})";

        private static EvaluatedExpressionKind GetKind(IRExpressionNode left, IRListNode<IRExpressionNode> values)
        {
            var kind = left.ResultKind;
            for (int i = 0; i < values.ChildCount; i++)
            {
                var valueKind = values.GetTypedChild(i).ResultKind;
                if (valueKind != EvaluatedExpressionKind.Table)
                {
                    kind = GetResultKind(kind, valueKind);
                }
            }

            return kind;
        }
    }

    /// <summary><c>x between (low .. high)</c> and <c>!between</c>; for datetimes, <c>high</c> may be a timespan offset from <c>low</c>.</summary>
    internal class IRBetweenExpressionNode : IRExpressionNode
    {
        public IRBetweenExpressionNode(IRExpressionNode left, IRExpressionNode low, IRExpressionNode high, bool negated, TypeSymbol resultType)
            : base(resultType, GetResultKind(GetResultKind(left.ResultKind, low.ResultKind), high.ResultKind))
        {
            Left = left ?? throw new ArgumentNullException(nameof(left));
            Low = low ?? throw new ArgumentNullException(nameof(low));
            High = high ?? throw new ArgumentNullException(nameof(high));
            Negated = negated;
        }

        public IRExpressionNode Left { get; }
        public IRExpressionNode Low { get; }
        public IRExpressionNode High { get; }
        public bool Negated { get; }

        public override int ChildCount => 3;
        public override IRNode GetChild(int index) =>
            index switch
            {
                0 => Left,
                1 => Low,
                2 => High,
                _ => throw new ArgumentOutOfRangeException(nameof(index)),
            };

        public override TResult? Accept<TResult, TContext>(IRNodeVisitor<TResult, TContext> visitor, TContext context)
            where TResult : class
        {
            return visitor.VisitBetweenExpression(this, context);
        }

        public override string ToString() => $"BetweenExpression{(Negated ? "(negated)" : string.Empty)}";
    }
}
