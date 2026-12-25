// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Linq;
using Kusto.Language.Syntax;

namespace BabyKusto.Core.InternalRepresentation
{
    internal partial class IRTranslator
    {
        public override IRNode VisitInExpression(InExpression node)
        {
            var op = node.Operator.Text.Replace(" ", string.Empty);
            var mode = op.EndsWith("~") ? InMatchMode.EqualIgnoreCase : InMatchMode.Equal;
            return TranslateIn(node.Left, node.Right, mode, negated: op.StartsWith("!"), node);
        }

        public override IRNode VisitHasAnyExpression(HasAnyExpression node)
        {
            return TranslateIn(node.Left, node.Right, InMatchMode.HasAny, negated: false, node);
        }

        public override IRNode VisitHasAllExpression(HasAllExpression node)
        {
            return TranslateIn(node.Left, node.Right, InMatchMode.HasAll, negated: false, node);
        }

        public override IRNode VisitBetweenExpression(BetweenExpression node)
        {
            var left = (IRExpressionNode)node.Left.Accept(this);
            var low = (IRExpressionNode)node.Right.First.Accept(this);
            var high = (IRExpressionNode)node.Right.Second.Accept(this);
            return new IRBetweenExpressionNode(left, low, high, negated: node.Operator.Text.StartsWith("!"), node.ResultType);
        }

        private IRNode TranslateIn(Expression leftSyntax, ExpressionList values, InMatchMode mode, bool negated, Expression node)
        {
            var left = (IRExpressionNode)leftSyntax.Accept(this);
            var irValues = values.Expressions.Select(e => (IRExpressionNode)e.Element.Accept(this)).ToList();
            return new IRInExpressionNode(left, IRListNode.From(irValues), mode, negated, node.ResultType);
        }
    }
}
