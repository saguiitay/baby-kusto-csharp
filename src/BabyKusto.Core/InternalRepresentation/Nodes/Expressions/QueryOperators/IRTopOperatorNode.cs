// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using Kusto.Language.Symbols;

namespace BabyKusto.Core.InternalRepresentation
{
    internal class IRTopOperatorNode : IRQueryOperatorNode
    {
        public IRTopOperatorNode(IRExpressionNode count, IRListNode<IROrderedExpressionNode> expressions, TypeSymbol resultType)
            : base(resultType)
        {
            this.Count = count ?? throw new ArgumentNullException(nameof(count));
            this.Expressions = expressions ?? throw new ArgumentNullException(nameof(expressions));
        }

        public IRExpressionNode Count { get; }

        public IRListNode<IROrderedExpressionNode> Expressions { get; }

        public override int ChildCount => 2;
        public override IRNode GetChild(int index) =>
            index switch
            {
                0 => Count,
                1 => Expressions,
                _ => throw new ArgumentOutOfRangeException(nameof(index)),
            };

        public override TResult? Accept<TResult, TContext>(IRNodeVisitor<TResult, TContext> visitor, TContext context)
            where TResult : class
        {
            return visitor.VisitTopOperator(this, context);
        }

        public override string ToString()
        {
            return $"TopOperator: {SchemaDisplay.GetText(ResultType)}";
        }
    }
}
