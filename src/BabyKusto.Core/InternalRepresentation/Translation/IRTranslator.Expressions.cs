// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using BabyKusto.Core.Evaluation.BuiltIns;
using BabyKusto.Core.Evaluation.BuiltIns.Impl;
using BabyKusto.Core.Extensions;
using Kusto.Language.Symbols;
using Kusto.Language.Syntax;
using Kusto.Language.Utils;
using Microsoft.Extensions.Internal;

namespace BabyKusto.Core.InternalRepresentation
{
    internal partial class IRTranslator : DefaultSyntaxVisitor<IRNode>
    {
        public override IRNode VisitSimpleNamedExpression(SimpleNamedExpression node)
        {
            return node.Expression.Accept(this);
        }

        public override IRNode VisitNameReference(NameReference node)
        {
            if (_rowScope != null)
            {
                int index = _rowScope.Members.IndexOf(node.ReferencedSymbol);
                if (index >= 0)
                {
                    return new IRRowScopeNameReferenceNode(node.ReferencedSymbol, node.ResultType, index);
                }
            }

            // If we know more about this symbol, use this info.
            // This is useful when the NameReference we are visiting is a user-defined-function parameter,
            // in which case we need this additional information to ascertain if the data is e.g. scalar or columnar.
            // TODO: Do this right. Look-up by string from global scope is likely to produce wrong results in many cases.
            // Ideally we'd want to track argument to parameter variable symbols.
            if (_inScopeSymbolInfos.TryGetValue(node.Name.SimpleName, out var resultKind))
            {
                return new IRNameReferenceNode(node.ReferencedSymbol, node.ResultType, resultKind);
            }

            return new IRNameReferenceNode(node.ReferencedSymbol, node.ResultType);
        }

        public override IRNode VisitLiteralExpression(LiteralExpression node)
        {
            var value = node.LiteralValue;
            // Kusto datetimes are UTC; the parser returns local time for literals with an offset or 'Z'.
            if (value is DateTime { Kind: DateTimeKind.Local } dt)
            {
                value = DateTime.SpecifyKind(dt.ToUniversalTime(), DateTimeKind.Unspecified);
            }

            return new IRLiteralExpressionNode(value, node.ResultType);
        }

        public override IRNode VisitDynamicExpression(DynamicExpression node)
        {
            var literalValue = (string)node.LiteralValue;
            try
            {
                var parsedValue = JsonNode.Parse(literalValue);
                return new IRLiteralExpressionNode(parsedValue, node.ResultType);
            }
            catch (JsonException)
            {
                try
                {
                    return new IRLiteralExpressionNode(JsonNode.Parse(NormalizeKustoJson(literalValue)), node.ResultType);
                }
                catch (JsonException)
                {
                    throw new InvalidOperationException($"A literal dynamic expression was provided that is valid in Kusto but doesn't conform to the stricter JSON parser used by BabyKusto. Please rewrite the literal expression to be properly formatted JSON (invalid input: \"{literalValue}\")");
                }
            }
        }

        /// <summary>Kusto dynamic literals allow single-quoted strings; convert them to JSON double-quoted strings.</summary>
        private static string NormalizeKustoJson(string text)
        {
            var sb = new System.Text.StringBuilder(text.Length);
            for (int i = 0; i < text.Length; i++)
            {
                var c = text[i];
                if (c == '"')
                {
                    int end = i + 1;
                    while (end < text.Length && text[end] != '"')
                    {
                        end += text[end] == '\\' ? 2 : 1;
                    }

                    sb.Append(text, i, Math.Min(end + 1, text.Length) - i);
                    i = end;
                }
                else if (c == '\'')
                {
                    sb.Append('"');
                    for (i++; i < text.Length && text[i] != '\''; i++)
                    {
                        if (text[i] == '\\' && i + 1 < text.Length)
                        {
                            sb.Append(text[i]).Append(text[++i]);
                        }
                        else
                        {
                            sb.Append(text[i] == '"' ? "\\\"" : text[i].ToString());
                        }
                    }

                    sb.Append('"');
                }
                else
                {
                    sb.Append(c);
                }
            }

            return sb.ToString();
        }

        public override IRNode VisitPathExpression(PathExpression node)
        {
            var irExpression = (IRExpressionNode)node.Expression.Accept(this);

            var selectorName = node.Selector as NameReference;
            if (selectorName == null)
            {
                throw new InvalidOperationException($"Expected path selector to be {TypeNameHelper.GetTypeDisplayName(typeof(NameReference))}, but found {TypeNameHelper.GetTypeDisplayName(node.Selector)}");
            }

            return new IRMemberAccessNode(irExpression, selectorName.SimpleName, node.ResultType);
        }

        public override IRNode VisitElementExpression(ElementExpression node)
        {
            var irExpression = (IRExpressionNode)node.Expression.Accept(this);

            var selector = node.Selector as BracketedExpression;
            if (selector == null)
            {
                throw new InvalidOperationException($"Expected element selector to be {TypeNameHelper.GetTypeDisplayName(typeof(NameReference))}, but found {TypeNameHelper.GetTypeDisplayName(node.Selector)}");
            }

            if (selector.Expression is not LiteralExpression literalExpressionSelector)
            {
                throw new InvalidOperationException($"Expected element selector expression to be {TypeNameHelper.GetTypeDisplayName(typeof(LiteralExpression))}, but found {TypeNameHelper.GetTypeDisplayName(selector.Expression)}");
            }

            var value = selector.Expression.Accept(this) as IRLiteralExpressionNode;
            if (value == null)
            {
                throw new InvalidOperationException($"Expected element selector expression to evaluate to {TypeNameHelper.GetTypeDisplayName(typeof(IRLiteralExpressionNode))}, but found {TypeNameHelper.GetTypeDisplayName(value)}");
            }

            if (value.Value is not string stringValue || stringValue == null)
            {
                throw new InvalidOperationException($"Element selector expression evaluated to null or to an unexpected data type ({TypeNameHelper.GetTypeDisplayName(value.Value)})");
            }

            return new IRMemberAccessNode(irExpression, stringValue, node.ResultType);
        }

        public override IRNode VisitCompoundStringLiteralExpression(CompoundStringLiteralExpression node)
        {
            return new IRLiteralExpressionNode(node.LiteralValue, node.ResultType);
        }

        public override IRNode VisitPipeExpression(PipeExpression node)
        {
            var irExpression = (IRExpressionNode)node.Expression.Accept(this);
            var oldRowScope = _rowScope;
            _rowScope = (TableSymbol)irExpression.ResultType;
            try
            {
                var irOperator = (IRQueryOperatorNode)node.Operator.Accept(this);

                return new IRPipeExpressionNode(irExpression, irOperator, node.ResultType);
            }
            finally
            {
                _rowScope = oldRowScope;
            }
        }

        public override IRNode VisitBinaryExpression(BinaryExpression node)
        {
            var signature = node.ReferencedSignature;
            if (signature == null)
            {
                throw new InvalidOperationException($"Unexpected binary expression operator missing referenced signature ({node}).");
            }

            var irLeft = (IRExpressionNode)node.Left.Accept(this);
            var irRight = (IRExpressionNode)node.Right.Accept(this);

            var irArguments = new[] { irLeft, irRight };
            var parameters = signature.GetArgumentParameters(new[] { node.Left, node.Right });
            if (!BuiltInOperators.TryGetOverload((OperatorSymbol)signature.Symbol, irArguments, parameters, out var overloadInfo))
            {
                throw UnsupportedKqlException.For($"operator '{node.Operator.Text}' on ({DescribeTypes(irArguments)})", node);
            }

            ApplyTypeCoercions(irArguments, overloadInfo!);
            return new IRBinaryExpressionNode(signature, overloadInfo!, irArguments[0], irArguments[1], node.ResultType);
        }

        public override IRNode VisitPrefixUnaryExpression(PrefixUnaryExpression node)
        {
            var signature = node.ReferencedSignature;
            if (signature == null)
            {
                throw new InvalidOperationException($"Unexpected unar expression operator missing referenced signature ({node}).");
            }

            var irExpression = (IRExpressionNode)node.Expression.Accept(this);

            var irArguments = new[] { irExpression };
            var parameters = signature.GetArgumentParameters(new[] { node.Expression });
            if (!BuiltInOperators.TryGetOverload((OperatorSymbol)signature.Symbol, irArguments, parameters, out var overloadInfo))
            {
                throw UnsupportedKqlException.For($"operator '{node.Operator.Text}' on ({DescribeTypes(irArguments)})", node);
            }

            ApplyTypeCoercions(irArguments, overloadInfo!);
            return new IRUnaryExpressionNode(signature, overloadInfo!, irExpression, node.ResultType);
        }

        public override IRNode VisitFunctionCallExpression(FunctionCallExpression node)
        {
            var signature = node.ReferencedSignature;
            if (signature == null)
            {
                throw new InvalidOperationException($"signature was null ({node}).");
            }

            var arguments = new Expression[node.ArgumentList.Expressions.Count];
            if (signature.Symbol == Kusto.Language.Aggregates.ArgMax || signature.Symbol == Kusto.Language.Aggregates.ArgMin)
            {
                for (int i = 0; i < arguments.Length; i++) arguments[i] = node.ArgumentList.Expressions[i].Element;
                return TranslateArgExtremum(node, signature, arguments);
            }

            var irArguments = new IRExpressionNode[arguments.Length];
            for (int i = 0; i < arguments.Length; i++)
            {
                var argument = node.ArgumentList.Expressions[i].Element;
                arguments[i] = argument;
                irArguments[i] = (IRExpressionNode)argument.Accept(this);
            }

            var parameters = signature.GetArgumentParameters(arguments);

            bool isUserFunction = signature.Declaration != null; // user functions have declarations
            if (isUserFunction)
            {
                var expansion = node.GetCalledFunctionBody();
                if (expansion == null)
                {
                    throw new InvalidOperationException($"Failed to get function expansion for {node.Name.SimpleName}.");
                }

                var paramSymbols = new VariableSymbol[arguments.Length];
                for (int i = 0; i < parameters.Count; i++)
                {
                    if (parameters[i].DeclaredTypes.Count != 1)
                    {
                        throw new InvalidOperationException($"Parameters with more than one declared type is not supported, found {parameters[i].DeclaredTypes.Count}.");
                    }

                    paramSymbols[i] = new VariableSymbol(parameters[i].Name, parameters[i].DeclaredTypes.Single());
                }

                IRFunctionBodyNode irFunctionBody;
                {
                    var nestedTranslator = new IRTranslator();
                    for (int i = 0; i < arguments.Length; i++)
                    {
                        // NOTE: For now we only support type coercions for scalars. Bad things may happen for tabular inputs, oh well...
                        if (irArguments[i].ResultType is ScalarSymbol && paramSymbols[i].Type.Simplify() != irArguments[i].ResultType.Simplify())
                        {
                            irArguments[i] = new IRCastExpressionNode(irArguments[i], paramSymbols[i].Type);
                        }

                        nestedTranslator.SetInScopeSymbolInfo(paramSymbols[i].Name, irArguments[i].ResultKind);
                    }

                    irFunctionBody = (IRFunctionBodyNode)expansion.Accept(nestedTranslator);
                }

                return new IRUserFunctionCallNode(signature, parameters, paramSymbols, irFunctionBody, IRListNode.From(irArguments), node.ResultType);
            }

            var functionSymbol = (FunctionSymbol)signature.Symbol;
            if (functionSymbol == Kusto.Language.Functions.Case)
            {
                var types = new TypeSymbol[irArguments.Length];
                for (int i = 0; i < types.Length; i++)
                    types[i] = i % 2 == 0 && i < types.Length - 1 ? ScalarTypes.Bool : node.ResultType;
                var overload = new ScalarOverloadInfo(new CaseFunctionImpl(), node.ResultType, types);
                ApplyTypeCoercions(irArguments, overload);
                return new IRBuiltInScalarFunctionCallNode(signature, overload, parameters, IRListNode.From(irArguments), node.ResultType);
            }

            if (functionSymbol == Kusto.Language.Functions.PackAll)
            {
                return TranslatePackAll(node, signature, parameters, irArguments);
            }

            if (BuiltInScalarFunctions.TryGetOverload(functionSymbol, irArguments, parameters, out var functionOverload))
            {
                Debug.Assert(functionOverload != null);
                ApplyTypeCoercions(irArguments, functionOverload);
                return new IRBuiltInScalarFunctionCallNode(signature, functionOverload, parameters, IRListNode.From(irArguments), node.ResultType);
            }
            else if (BuiltInAggregates.TryGetOverload(functionSymbol, irArguments, parameters, out var aggregateOverload))
            {
                Debug.Assert(aggregateOverload != null);
                ApplyTypeCoercions(irArguments, aggregateOverload);
                return new IRAggregateCallNode(signature, aggregateOverload, parameters, IRListNode.From(irArguments), node.ResultType);
            }
            else if (BuiltInWindowFunctions.TryGetOverload(functionSymbol, irArguments, parameters, out var windowFunctionOverload))
            {
                Debug.Assert(windowFunctionOverload != null);
                ApplyTypeCoercions(irArguments, windowFunctionOverload);
                return new IRBuiltInWindowFunctionCallNode(signature, windowFunctionOverload, parameters, IRListNode.From(irArguments), node.ResultType);
            }
            else
            {
                throw UnsupportedKqlException.For($"function {functionSymbol.Name}({DescribeTypes(irArguments)})", node);
            }
        }

        private static string DescribeTypes(IRExpressionNode[] arguments) =>
            string.Join(", ", arguments.Select(a => SchemaDisplay.GetText(a.ResultType)));

        private IRNode TranslatePackAll(FunctionCallExpression node, Signature signature, IReadOnlyList<Parameter> parameters, IRExpressionNode[] irArguments)
        {
            if (_rowScope == null)
            {
                throw UnsupportedKqlException.For("pack_all() outside a row context", node);
            }

            bool ignoreNullEmpty = false;
            if (irArguments.Length == 1)
            {
                if (irArguments[0] is not IRLiteralExpressionNode { Value: bool ignore })
                {
                    throw UnsupportedKqlException.For("pack_all() with a non-literal argument", node);
                }

                ignoreNullEmpty = ignore;
            }

            var columns = _rowScope.Columns;
            var columnArguments = new IRExpressionNode[columns.Count];
            var columnTypes = new TypeSymbol[columns.Count];
            for (int i = 0; i < columns.Count; i++)
            {
                columnArguments[i] = new IRRowScopeNameReferenceNode(columns[i], columns[i].Type, i);
                columnTypes[i] = columns[i].Type;
            }

            var overload = new ScalarOverloadInfo(new PackAllFunctionImpl(columns.Select(c => c.Name).ToArray(), ignoreNullEmpty), ScalarTypes.Dynamic, columnTypes);
            return new IRBuiltInScalarFunctionCallNode(signature, overload, parameters, IRListNode.From(columnArguments), node.ResultType);
        }

        private static void ApplyTypeCoercions(IRExpressionNode[] irArguments, OverloadInfoBase overloadInfo)
        {
            for (int i = 0; i < irArguments.Length; i++)
            {
                if (overloadInfo.ParameterTypes[i].Simplify() != irArguments[i].ResultType.Simplify())
                {
                    irArguments[i] = new IRCastExpressionNode(irArguments[i], overloadInfo.ParameterTypes[i]);
                }
            }
        }

        public override IRNode VisitMaterializeExpression(MaterializeExpression node)
        {
            var irExpression = (IRExpressionNode)node.Expression.Accept(this);
            return new IRMaterializeExpressionNode(irExpression, node.ResultType);
        }

        public override IRNode VisitParenthesizedExpression(ParenthesizedExpression node)
        {
            return node.Expression.Accept(this);
        }

        public override IRNode VisitDataTableExpression(DataTableExpression node)
        {
            int numColumns = node.Schema.Columns.Count;

            if (node.Values.Count % numColumns != 0)
            {
                throw new InvalidOperationException($"Expected number of values ({node.Values.Count}) to be a multiple of the number of columns ({numColumns}).");
            }

            var data = new object?[node.Values.Count];
            for (int i = 0; i < node.Values.Count; i++)
            {
                var irLiteralExpression = node.Values[i].Element.Accept(this);
                if (irLiteralExpression is not IRLiteralExpressionNode literalExpression)
                {
                    throw new InvalidOperationException($"Expected literal expression in datatable values, found {TypeNameHelper.GetTypeDisplayName(irLiteralExpression)}.");
                }

                data[i] = literalExpression.Value;
            }

            return new IRDataTableExpression(data, node.ResultType);
        }

        public override IRNode VisitToScalarExpression(ToScalarExpression node)
        {
            var irExpression = (IRExpressionNode)node.Expression.Accept(this);
            return new IRToScalarExpressionNode(irExpression, node.ResultType);
        }
    }
}
