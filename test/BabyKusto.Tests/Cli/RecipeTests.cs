// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Linq;
using BabyKusto.Cli;
using BabyKusto.Cli.Sources;
using FluentAssertions;
using Xunit;

namespace BabyKusto.Tests.Cli;

public class RecipeTests
{
    [Fact]
    public void Expand_PutsOnlyValidatedIntegersIntoKql()
    {
        var request = Recipes.Expand("largest-files", new Dictionary<string, string> { ["dir"] = "src", ["top"] = "7" });
        request.Query.Should().Be("Files | top 7 by sizeBytes desc | project relativePath, sizeBytes, lastModified");
        request.Bindings.Should().ContainSingle().Which.Should().Be(new Binding("Files", "files:src"));
    }

    [Theory]
    [InlineData("top", "7 | take 1")]
    [InlineData("dir", "src?includeHidden=true")]
    [InlineData("nope", "1")]
    public void Expand_RejectsInvalidParameters(string name, string value)
    {
        var act = () => Recipes.Expand("largest-files", new Dictionary<string, string> { [name] = value });
        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void AllRecipes_ExpandWithDefaultsOrPlaceholders()
    {
        foreach (var recipe in Recipes.All)
        {
            var args = recipe.Params.Where(p => p.Default == null).ToDictionary(p => p.Name, _ => "x");
            var request = Recipes.Expand(recipe.Name, args);
            request.Query.Should().NotContain("{");
            request.Bindings.Should().NotBeEmpty();
            foreach (var b in request.Bindings.Where(b => !Snapshots.IsIdentifier(b.Source))) SourceSpec.Parse(b.Source);
        }
    }
}
