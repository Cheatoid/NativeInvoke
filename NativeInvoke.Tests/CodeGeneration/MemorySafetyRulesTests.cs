using NativeInvoke.Tests.Helpers;

namespace NativeInvoke.Tests.CodeGeneration;

/// <summary>
/// Tests for code generation under C# 15 updated memory safety rules
/// </summary>
[TestFixture]
public class MemorySafetyRulesTests
{
  private static readonly IIncrementalGenerator Generator = new NativeImportGenerator();

  private const string TestInterface = @"
    [NativeImportMethod]
    int Add(int a, int b);";

  [Test]
  public void GenerateCode_WithoutFeatureFlag_EmitsLegacyUnsafeClass()
  {
    // Arrange
    var sourceCode = SourceGeneratorTestHelpers.CreateTestSource(
      "\"testlib\"", TestInterface, "TestClass");

    // Act
    var (_, generatedSources) = SourceGeneratorTestHelpers.RunGenerator(sourceCode, Generator);

    // Assert
    var generatedCode = SourceGeneratorTestHelpers.GetGeneratedSource(generatedSources, "TestClass.TestProperty");
    Assert.That(generatedCode, Is.Not.Null);

    Assert.That(generatedCode, Does.Contain("private sealed unsafe class"));
    Assert.That(generatedCode, Does.Not.Contain("unsafe {"));
  }

  [Test]
  public void GenerateCode_WithUpdatedMemorySafetyRules_OmitsUnsafeOnTypeDeclaration()
  {
    // Arrange
    var sourceCode = SourceGeneratorTestHelpers.CreateTestSource(
      "\"testlib\"", TestInterface, "TestClass");

    var optionsProvider = new TestAnalyzerConfigOptionsProvider(new Dictionary<string, string>
    {
      ["build_property.Features"] = "updated-memory-safety-rules"
    });

    // Act
    var (_, generatedSources) = SourceGeneratorTestHelpers.RunGenerator(sourceCode, Generator, optionsProvider: optionsProvider);

    // Assert
    var generatedCode = SourceGeneratorTestHelpers.GetGeneratedSource(generatedSources, "TestClass.TestProperty");
    Assert.That(generatedCode, Is.Not.Null);

    // 'unsafe' on a type declaration is an error (CS9377) under updated memory safety rules
    Assert.That(generatedCode, Does.Not.Contain("unsafe class"));
    Assert.That(generatedCode, Does.Contain("private sealed class"));

    // Memory-accessing operations are wrapped in explicit unsafe blocks instead
    Assert.That(generatedCode, Does.Contain("unsafe"));
    Assert.That(generatedCode, Does.Contain("return __fp_Add"));
  }

  [Test]
  public void GenerateCode_WithOtherFeaturesOnly_EmitsLegacyUnsafeClass()
  {
    // Arrange
    var sourceCode = SourceGeneratorTestHelpers.CreateTestSource(
      "\"testlib\"", TestInterface, "TestClass");

    var optionsProvider = new TestAnalyzerConfigOptionsProvider(new Dictionary<string, string>
    {
      ["build_property.Features"] = "some-other-feature"
    });

    // Act
    var (_, generatedSources) = SourceGeneratorTestHelpers.RunGenerator(sourceCode, Generator, optionsProvider: optionsProvider);

    // Assert
    var generatedCode = SourceGeneratorTestHelpers.GetGeneratedSource(generatedSources, "TestClass.TestProperty");
    Assert.That(generatedCode, Is.Not.Null);

    Assert.That(generatedCode, Does.Contain("private sealed unsafe class"));
  }

  private sealed class TestAnalyzerConfigOptionsProvider : AnalyzerConfigOptionsProvider
  {
    private readonly AnalyzerConfigOptions _options;

    public TestAnalyzerConfigOptionsProvider(IDictionary<string, string> globalOptions)
    {
      _options = new TestAnalyzerConfigOptions(globalOptions);
    }

    public override AnalyzerConfigOptions GlobalOptions => _options;

    public override AnalyzerConfigOptions GetOptions(SyntaxTree tree) => _options;

    public override AnalyzerConfigOptions GetOptions(AdditionalText textFile) => _options;
  }

  private sealed class TestAnalyzerConfigOptions : AnalyzerConfigOptions
  {
    private readonly IDictionary<string, string> _options;

    public TestAnalyzerConfigOptions(IDictionary<string, string> options)
    {
      _options = options;
    }

    public override bool TryGetValue(string key, out string value) =>
      _options.TryGetValue(key, out value!);
  }
}
