// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using Kusto.Language.Symbols;
using Kusto.Language.Syntax;

namespace BabyKusto.Core.InternalRepresentation
{
    internal partial class IRTranslator
    {
        public override IRNode VisitSortOperator(SortOperator node)
        {
            var expressions = new List<IROrderedExpressionNode>();
            foreach (var expression in node.Expressions)
            {
                expressions.Add(TranslateOrderedExpression(expression.Element, node.ResultType));
            }

            return new IRSortOperatorNode(IRListNode.From(expressions), node.ResultType);
        }

        public override IRNode VisitTopOperator(TopOperator node)
        {
            var count = (IRExpressionNode)node.Expression.Accept(this);
            var expression = TranslateOrderedExpression(node.ByExpression, node.ResultType);
            return new IRTopOperatorNode(count, IRListNode.From(new List<IROrderedExpressionNode> { expression }), node.ResultType);
        }

        private IROrderedExpressionNode TranslateOrderedExpression(Expression expression, TypeSymbol resultType)
        {
            SortDirections sortDirection;
            NullsDirections nullsDirection;
            Expression underlyingExpression;

            if (expression is OrderedExpression orderedExpression)
            {
                var ordering = orderedExpression.Ordering;
                sortDirection = ordering.AscOrDescKeyword?.Kind switch
                {
                    null => SortDirections.Desc,
                    SyntaxKind.AscKeyword => SortDirections.Asc,
                    SyntaxKind.DescKeyword => SortDirections.Desc,
                    SyntaxKind.GrannyAscKeyword => SortDirections.GrannyAsc,
                    SyntaxKind.GrannyDescKeyword => SortDirections.GrannyDesc,
                    _ => throw new InvalidOperationException($"Unexpected ordering kind {ordering.AscOrDescKeyword.Kind}"),
                };
                nullsDirection = ordering.NullsClause?.FirstOrLastKeyword.Kind switch
                {
                    null => (sortDirection == SortDirections.Asc || sortDirection == SortDirections.GrannyAsc) ? NullsDirections.First : NullsDirections.Last,
                    SyntaxKind.FirstKeyword => NullsDirections.First,
                    SyntaxKind.LastKeyword => NullsDirections.Last,
                    _ => throw new InvalidOperationException($"Unexpected nulls ordering kind {ordering.NullsClause.Kind}"),
                };
                underlyingExpression = orderedExpression.Expression;
            }
            else
            {
                sortDirection = SortDirections.Desc;
                nullsDirection = NullsDirections.Last;
                underlyingExpression = expression;
            }

            var irExpression = (IRExpressionNode)underlyingExpression.Accept(this);
            return new IROrderedExpressionNode(irExpression, sortDirection, nullsDirection, resultType);
        }
    }
}