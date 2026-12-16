using System.Reflection;
using System.Runtime.Loader;
using System.Text.RegularExpressions;
using Faro.Tests.Persistence;
using Faro.Tests.Shared;
using Faro.VectorData;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.Extensions.VectorData;
using Xunit;

namespace Faro.Tests.Readme;

public sealed class ReadmeSampleTests : PersistenceTestBase
{
    private const string Inputs = """
        float[] embedding = new float[768];
        embedding[0] = 1;
        float[] queryEmbedding = (float[])embedding.Clone();
        """;

    private const string Payload = """
        var doc = new Doc { Tenant = "acme", Year = 2022, Tags = ["rag"], Text = "ação" };
        """;

    [Theory]
    [InlineData("README.md", 7)]
    [InlineData("README.pt-BR.md", 6)]
    public async Task EveryCSharpExampleRunsAgainstFaro(string fileName, int blockCount)
    {
        string[] blocks = ReadBlocks(fileName);
        Assert.Equal(blockCount, blocks.Length);
        bool splitQuickStart = blockCount == 7;
        int hnsw = splitQuickStart ? 2 : 1;
        if (splitQuickStart)
        {
            blocks[0] += blocks[1];
        }

        // The first inserted node has id zero and one-hot self distance zero. Deleting the sole
        // node leaves no matches. All fixture records are acme and match the text "ação".
        await Run(blocks[0], Inputs, """
            Check(id == 0 && hits.Length == 1 && hits[0].Id == 0 && hits[0].Score == 0);
            Check(written == 1 && buffer[0].Id == 0 && buffer[0].Score == 0);
            """);
        await Run(blocks[hnsw], Inputs, """
            Check(id == 0 && hits.Length == 1 && hits[0].Id == 0 && hits[0].Score == 0);
            Check(wider.Length == 1 && wider[0].Id == 0 && index.Search(queryEmbedding, 1).Length == 0);
            """);
        await Run(blocks[hnsw + 1], Inputs + (splitQuickStart
            ? "float[][] sample = [embedding];" : "float[][] amostra = [embedding];"), """
            foreach (var hit in new[] {
                (index.Add(embedding), index.Search(queryEmbedding, 1)),
                (flat8.Add(embedding), flat8.Search(queryEmbedding, 1)),
                (binary.Add(embedding), binary.Search(queryEmbedding, 1))
            })
            {
                Check(hit.Item1 == 0 && hit.Item2.Length == 1 && hit.Item2[0].Id == 0 && hit.Item2[0].Score == 0);
            }
            """);
        await Run(blocks[hnsw + 2], Inputs + Payload, """
            Check(id == 0 && hits.Length == 1 && hits[0].Id == 0 && hits[0].Score == 0);
            Check(hybrid.Length == 1 && hybrid[0].Id == 0 && hybrid[0].TextRank == 1);
            """);
        await Run(blocks[hnsw + 3], Inputs + """
            var article = new Article { Id = "seed", Tenant = "acme", Year = 2022,
                                        Tags = ["rag"], Text = "ação", Vector = embedding };
            """, """
            var found = new List<string>();
            await foreach (var hit in articles.SearchAsync(queryEmbedding, 10))
                found.Add(hit.Record.Id);
            Check(found.Count == 1 && found[0] == "seed");
            """);
        await Run(blocks[hnsw + 4], Inputs + Payload + """
            string databasePath = args[0];
            var schema = new PayloadSchema<Doc>().Keyword("tenant", d => d.Tenant).FullText("text", d => d.Text);
            (string, float[], Doc)[] items = [("batch", embedding, doc)];
            var itens = items;
            """, """
            Check(hits.Length == 3 && hits.All(hit => hit.Score == 0));
            Check(hybrid.Length == 3 && hybrid.All(hit => hit.TextRank > 0));
            db.Dispose();
            using var reopened = FaroDb.Open(databasePath);
            Check(reopened.CollectionNames.SequenceEqual(new[] { "docs" }));
            """, ContextFrom(blocks[hnsw + 2]));
    }

    [Fact]
    public async Task SpecApiExampleRunsAgainstFaro()
    {
        string block = Assert.Single(ReadBlocks("SPEC.md"));
        await Run(block, Inputs + Payload + """
            string databasePath = args[0];
            var schema = new PayloadSchema<Doc>().Keyword("tenant", d => d.Tenant).FullText("text", d => d.Text);
            string id = "seed";
            var vector = embedding;
            var queryVector = queryEmbedding;
            doc.Text = "texto da busca";
            """, """
            Check(hits.Length == 1 && hits[0].Key == "seed" && hits[0].Score == 0);
            Check(hybrid.Length == 1 && hybrid[0].Key == "seed" && hybrid[0].TextRank == 1);
            """, ContextFrom(ReadBlocks("README.md")[4]));
    }

    private static string[] ReadBlocks(string fileName) =>
        Regex.Matches(File.ReadAllText(Path.Combine(CrashWorkerProcess.RepositoryRoot(), fileName)),
            @"(?m)^ *```csharp\r?\n([\s\S]*?)^ *```")
            .Select(match => match.Groups[1].Value).ToArray();

    private static string ContextFrom(string block) =>
        CSharpSyntaxTree.ParseText(block).GetCompilationUnitRoot().Members.OfType<ClassDeclarationSyntax>().Single().ToFullString();

#pragma warning disable IL2026, IL2072, IL2075, IL3000, IL3050 // Roslyn and loading emitted assemblies are test-host operations.
    private async Task Run(string block, string inputs, string expectations, string extraTypes = "")
    {
        CompilationUnitSyntax parsed = CSharpSyntaxTree.ParseText(block).GetCompilationUnitRoot();
        Assert.DoesNotContain(parsed.GetDiagnostics(), d => d.Severity == DiagnosticSeverity.Error);
        string source = """
            using System;
            using System.Collections.Generic;
            using System.Linq;
            using System.Text.Json.Serialization;
            using Faro;
            using Faro.Filtering;
            using Faro.Hybrid;
            using Faro.Payload;
            using Faro.Tests.Shared;
            """ + "\n" + string.Concat(parsed.Usings.Select(x => x.ToFullString())) + "\n" + """
            static void Check(bool ok)
            {
                if (!ok) throw new InvalidOperationException("Documented example returned unexpected results.");
            }
            """ + "\n" + inputs + "\n"
            + string.Concat(parsed.Members.OfType<GlobalStatementSyntax>().Select(x => x.ToFullString()))
            + "\n" + expectations + "\n"
            + string.Concat(parsed.Members.OfType<TypeDeclarationSyntax>().Select(x => x.ToFullString()))
            + "\n" + extraTypes;

        string[] platform = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator);
        var references = platform.Concat(new[]
            {
                typeof(FaroDb).Assembly.Location, typeof(Doc).Assembly.Location,
                typeof(FaroVectorStore).Assembly.Location, typeof(VectorStore).Assembly.Location,
            })
            .Distinct(StringComparer.Ordinal).Select(path => MetadataReference.CreateFromFile(path));
        string assemblyName = "ReadmeSample_" + Guid.NewGuid().ToString("N");
        Compilation compilation = CSharpCompilation.Create(assemblyName, [CSharpSyntaxTree.ParseText(source)], references,
            new CSharpCompilationOptions(OutputKind.ConsoleApplication, nullableContextOptions: NullableContextOptions.Enable));
        if (source.Contains("[JsonSerializable(", StringComparison.Ordinal))
        {
            Assembly generatorAssembly = AssemblyLoadContext.Default.LoadFromAssemblyPath(
                Path.Combine(AppContext.BaseDirectory, "System.Text.Json.SourceGeneration.dll"));
            var generator = (IIncrementalGenerator)Activator.CreateInstance(
                generatorAssembly.GetType("System.Text.Json.SourceGeneration.JsonSourceGenerator", throwOnError: true)!)!;
            CSharpGeneratorDriver.Create(generator).RunGeneratorsAndUpdateCompilation(compilation,
                out compilation, out var diagnostics, TestContext.Current.CancellationToken);
            Assert.DoesNotContain(diagnostics, d => d.Severity == DiagnosticSeverity.Error);
        }

        using var output = new MemoryStream();
        var emitted = compilation.Emit(output, cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(emitted.Success, string.Join("\n", emitted.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)));
        output.Position = 0;
        var context = new AssemblyLoadContext(assemblyName, isCollectible: true);
        try
        {
            Assembly assembly = context.LoadFromStream(output);
            MethodInfo entry = assembly.EntryPoint!;
            MethodInfo run = entry.DeclaringType!.GetMethod("<Main>$", BindingFlags.Static | BindingFlags.NonPublic) ?? entry;
            if (run.Invoke(null, [new[] { DbPath(assemblyName + ".faro") }]) is Task task)
            {
                await task;
            }
        }
        finally
        {
            context.Unload();
        }
    }
#pragma warning restore IL2026, IL2072, IL2075, IL3000, IL3050
}
