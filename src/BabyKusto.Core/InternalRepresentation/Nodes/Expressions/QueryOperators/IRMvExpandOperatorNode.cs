// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using Kusto.Language.Symbols;

namespace BabyKusto.Core.InternalRepresentation
{
    internal class IRMvExpandOperatorNode : IRQueryOperatorNode
    {
        /// <param name="expressions">Expressions to expand, evaluated against the input row scope.</param>
        /// <param name="expandedColumnIndexes">For each expression, the index of the output column that receives the expanded values.</param>
        /// <param name="passThroughColumnIndexes">For each output column, the index of the input column it copies, or -1 if it is an expanded / item index column.</param>
        /// <param name="itemIndexColumnIndex">Index of the output column for <c>with_itemindex</c>, or -1.</param>
        /// <param name="bagExpansionAsArray">Whether property bags expand to <c>[key, value]</c> arrays (<c>bagexpansion=array</c>) instead of <c>{key: value}</c> bags.</param>
        /// <param name="rowLimit">Optional per-row cap on the number of produced rows (<c>limit N</c>).</param>
        public IRMvExpandOperatorNode(
            IRListNode<IRExpressionNode> expressions,
            IReadOnlyList<int> expandedColumnIndexes,
            IReadOnlyList<int> passThroughColumnIndexes,
            int itemIndexColumnIndex,
            bool bagExpansionAsArray,
            IRExpressionNode? rowLimit,
            TypeSymbol resultType)
            : base(resultType)
        {
            Expressions = expressions ?? throw new ArgumentNullException(nameof(expressions));
            ExpandedColumnIndexes = expandedColumnIndexes ?? throw new ArgumentNullException(nameof(expandedColumnIndexes));
            PassThroughColumnIndexes = passThroughColumnIndexes ?? throw new ArgumentNullException(nameof(passThroughColumnIndexes));
            ItemIndexColumnIndex = itemIndexColumnIndex;
            BagExpansionAsArray = bagExpansionAsArray;
            RowLimit = rowLimit;
        }

        public IRListNode<IRExpressionNode> Expressions { get; }
        public IReadOnlyList<int> ExpandedColumnIndexes { get; }
        public IReadOnlyList<int> PassThroughColumnIndexes { get; }
        public int ItemIndexColumnIndex { get; }
        public bool BagExpansionAsArray { get; }
        public IRExpressionNode? RowLimit { get; }

        public override int ChildCount => RowLimit == null ? 1 : 2;
        public override IRNode GetChild(int index) =>
            index switch
            {
                0 => Expressions,
                1 when RowLimit != null => RowLimit,
                _ => throw new ArgumentOutOfRangeException(nameof(index)),
            };

        public override TResult? Accept<TResult, TContext>(IRNodeVisitor<TResult, TContext> visitor, TContext context)
            where TResult : class
        {
            return visitor.VisitMvExpandOperator(this, context);
        }

        public override string ToString()
        {
            return $"MvExpandOperator: {SchemaDisplay.GetText(ResultType)}";
        }
    }
}
