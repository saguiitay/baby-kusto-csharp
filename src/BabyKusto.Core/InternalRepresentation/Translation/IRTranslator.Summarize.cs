// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Collections.Generic;
using System.Linq;
using BabyKusto.Core.Evaluation.BuiltIns;
using BabyKusto.Core.Evaluation.BuiltIns.Impl;
using Kusto.Language.Symbols;
using Kusto.Language.Syntax;
using Kusto.Language.Utils;

namespace BabyKusto.Core.InternalRepresentation
{
    internal partial class IRTranslator
    {
        private IRNode TranslateArgExtremum(FunctionCallExpression node, Signature signature, Expression[] arguments)
        {
            var key = (IRExpressionNode)arguments[0].Accept(this);
            var values = new List<IRExpressionNode> { key };
            if (node.ResultType is TupleSymbol tuple)
            {
                if (arguments.Any(a => a is StarExpression))
                {
                    if (_rowScope == null) throw UnsupportedKqlException.For("wildcard outside a row context", node);
                    // The binder expands '*' in output order, excluding group keys and duplicate inputs.
                    var computed = new Queue<Expression>(arguments.Skip(1).Where(a => a is not (StarExpression or NameReference)));
                    foreach (var column in tuple.Columns.Skip(1))
                    {
                        int index = _rowScope.Members.IndexOf(column);
                        if (index >= 0)
                            values.Add(new IRRowScopeNameReferenceNode(column, column.Type, index));
                        else if (computed.TryDequeue(out var expression))
                            values.Add((IRExpressionNode)expression.Accept(this));
                        else
                            throw UnsupportedKqlException.For("mixed wildcard projection in " + signature.Symbol.Name, node);
                    }
                }
                else
                {
                    foreach (var expression in arguments.Skip(1)) values.Add((IRExpressionNode)expression.Accept(this));
                }
                if (values.Count != tuple.Columns.Count)
                    throw UnsupportedKqlException.For("projection in " + signature.Symbol.Name, node);
            }

            var impl = new ArgExtremum(key, signature.Symbol == Kusto.Language.Aggregates.ArgMax, node.ResultType);
            var overload = new AggregateOverloadInfo(impl, node.ResultType, values.Select(v => v.ResultType).ToArray());
            return new IRAggregateCallNode(signature, overload, signature.GetArgumentParameters(arguments), IRListNode.From(values), node.ResultType);
        }

        public override IRNode VisitSummarizeOperator(SummarizeOperator node)
        {
            List<IRExpressionNode> byColumns = new();
            if (node.ByClause != null)
            {
                int byExpressionsCount = node.ByClause.Expressions.Count;
                for (int i = 0; i < byExpressionsCount; i++)
                {
                    var expression = node.ByClause.Expressions[i].Element;
                    var irExpression = (IRExpressionNode)expression.Accept(this);
                    byColumns.Add(irExpression);
                }
            }

            List<IRExpressionNode> aggregations = new();
            for (int i = 0; i < node.Aggregates.Count; i++)
            {
                var expression = node.Aggregates[i].Element;
                var irExpression = (IRExpressionNode)expression.Accept(this);
                aggregations.Add(irExpression);
            }

            return new IRSummarizeOperatorNode(IRListNode.From(aggregations), IRListNode.From(byColumns), node.ResultType);
        }
    }
}
