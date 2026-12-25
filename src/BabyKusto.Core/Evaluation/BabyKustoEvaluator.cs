// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using BabyKusto.Core.InternalRepresentation;

namespace BabyKusto.Core.Evaluation
{
    internal static class BabyKustoEvaluator
    {
        internal static EvaluationResult? Evaluate(IRNode root, LocalScope scope)
        {
            var evaluator = new TreeEvaluator();
            return root.Accept(evaluator, new EvaluationContext(scope));
        }

        /// <summary>Evaluates every statement and collects the results of the top-level expression statements.</summary>
        internal static IReadOnlyList<EvaluationResult> EvaluateAll(IRNode root, LocalScope scope)
        {
            var evaluator = new TreeEvaluator();
            var context = new EvaluationContext(scope);
            if (root is not IRQueryBlockNode block)
            {
                return root.Accept(evaluator, context) is { } single ? new[] { single } : Array.Empty<EvaluationResult>();
            }

            var results = new List<EvaluationResult>();
            for (int i = 0; i < block.Statements.ChildCount; i++)
            {
                var statement = block.Statements.GetChild(i);
                var result = statement.Accept(evaluator, context);
                if (statement is IRExpressionStatementNode && result != null)
                {
                    results.Add(result);
                }
            }

            return results;
        }
    }
}
