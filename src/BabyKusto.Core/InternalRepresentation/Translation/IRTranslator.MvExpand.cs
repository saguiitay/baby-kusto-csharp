// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using BabyKusto.Core.Extensions;
using Kusto.Language.Symbols;
using Kusto.Language.Syntax;

namespace BabyKusto.Core.InternalRepresentation
{
    internal partial class IRTranslator
    {
        public override IRNode VisitMvExpandOperator(MvExpandOperator node)
        {
            Debug.Assert(_rowScope != null);

            string? itemIndexColumnName = null;
            bool bagExpansionAsArray = false;
            foreach (var parameter in node.Parameters)
            {
                var parameterName = parameter.Name.SimpleName;
                switch (parameterName)
                {
                    case "with_itemindex":
                        itemIndexColumnName = ((NameDeclaration)parameter.Expression).SimpleName;
                        break;
                    case "bagexpansion":
                    case "kind":
                        var value = parameter.Expression.ToString().Trim();
                        bagExpansionAsArray = value switch
                        {
                            "bag" => false,
                            "array" => true,
                            _ => throw new NotSupportedException($"mv-expand {parameterName}={value} is not supported. Supported values are 'bag' and 'array'."),
                        };
                        break;
                    default:
                        throw new NotSupportedException($"mv-expand parameter '{parameterName}' is not supported.");
                }
            }

            var resultColumns = ((TableSymbol)node.ResultType).Columns;
            var inputColumnNames = new HashSet<string>();
            foreach (var member in _rowScope.Columns)
            {
                inputColumnNames.Add(member.Name);
            }

            // Output column names explicitly known from the syntax (named expressions or column references).
            var explicitNames = new HashSet<string>();
            foreach (var element in node.Expressions)
            {
                var name = GetExplicitMvExpandName(element.Element.Expression);
                if (name != null)
                {
                    explicitNames.Add(name);
                }
            }

            // Unnamed computed expressions (e.g. `mv-expand d.items`) get new columns appended by Kusto in expression order.
            var implicitNewColumnIndexes = new Queue<int>();
            for (int i = 0; i < resultColumns.Count; i++)
            {
                var name = resultColumns[i].Name;
                if (!inputColumnNames.Contains(name) && !explicitNames.Contains(name) && name != itemIndexColumnName)
                {
                    implicitNewColumnIndexes.Enqueue(i);
                }
            }

            var expressions = new List<IRExpressionNode>();
            var expandedColumnIndexes = new List<int>();
            var expandedColumnIndexSet = new HashSet<int>();
            foreach (var element in node.Expressions)
            {
                var mvExpandExpression = element.Element;
                var expression = mvExpandExpression.Expression;
                var name = GetExplicitMvExpandName(expression);

                int outputIndex;
                if (name != null)
                {
                    outputIndex = IndexOfColumn(resultColumns, name);
                }
                else if (implicitNewColumnIndexes.Count > 0)
                {
                    outputIndex = implicitNewColumnIndexes.Dequeue();
                }
                else
                {
                    outputIndex = -1;
                }

                if (outputIndex < 0)
                {
                    throw new InvalidOperationException($"Unable to determine the output column for mv-expand expression '{expression.ToString().Trim()}'.");
                }

                var sourceExpression = expression is SimpleNamedExpression named ? named.Expression : expression;
                if (sourceExpression.ResultType.Simplify() != ScalarTypes.Dynamic)
                {
                    throw new NotSupportedException($"mv-expand is only supported on expressions of type dynamic (got {SchemaDisplay.GetText(sourceExpression.ResultType)} for '{sourceExpression.ToString().Trim()}').");
                }

                var targetType = resultColumns[outputIndex].Type.Simplify();
                if (targetType != ScalarTypes.Dynamic &&
                    targetType != ScalarTypes.String &&
                    targetType != ScalarTypes.Long &&
                    targetType != ScalarTypes.Int &&
                    targetType != ScalarTypes.Real &&
                    targetType != ScalarTypes.Bool &&
                    targetType != ScalarTypes.DateTime &&
                    targetType != ScalarTypes.TimeSpan)
                {
                    throw new NotSupportedException($"mv-expand to typeof({SchemaDisplay.GetText(targetType)}) is not supported.");
                }

                if (!expandedColumnIndexSet.Add(outputIndex))
                {
                    throw new NotSupportedException($"mv-expand with multiple expressions targeting the same column '{resultColumns[outputIndex].Name}' is not supported.");
                }

                expressions.Add((IRExpressionNode)sourceExpression.Accept(this));
                expandedColumnIndexes.Add(outputIndex);
            }

            int itemIndexColumnIndex = itemIndexColumnName == null ? -1 : IndexOfColumn(resultColumns, itemIndexColumnName);
            if (itemIndexColumnName != null && itemIndexColumnIndex < 0)
            {
                throw new InvalidOperationException($"Unable to find mv-expand item index column '{itemIndexColumnName}'.");
            }

            var passThroughColumnIndexes = new int[resultColumns.Count];
            for (int i = 0; i < resultColumns.Count; i++)
            {
                if (expandedColumnIndexSet.Contains(i) || i == itemIndexColumnIndex)
                {
                    passThroughColumnIndexes[i] = -1;
                    continue;
                }

                var inputIndex = IndexOfColumn(_rowScope.Columns, resultColumns[i].Name);
                if (inputIndex < 0)
                {
                    throw new InvalidOperationException($"Unable to map mv-expand output column '{resultColumns[i].Name}' to an input column.");
                }

                passThroughColumnIndexes[i] = inputIndex;
            }

            IRExpressionNode? rowLimit = null;
            if (node.RowLimitClause != null)
            {
                rowLimit = (IRExpressionNode)node.RowLimitClause.RowLimit.Accept(this);
            }

            return new IRMvExpandOperatorNode(
                IRListNode.From(expressions),
                expandedColumnIndexes,
                passThroughColumnIndexes,
                itemIndexColumnIndex,
                bagExpansionAsArray,
                rowLimit,
                node.ResultType);
        }

        private static string? GetExplicitMvExpandName(Expression expression)
        {
            return expression switch
            {
                SimpleNamedExpression named => named.Name.SimpleName,
                NameReference nameReference => nameReference.SimpleName,
                _ => null,
            };
        }

        private static int IndexOfColumn(IReadOnlyList<ColumnSymbol> columns, string name)
        {
            for (int i = 0; i < columns.Count; i++)
            {
                if (columns[i].Name == name)
                {
                    return i;
                }
            }

            return -1;
        }
    }
}
