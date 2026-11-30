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

  private static CSharpParseOptions ParseOptionsWith(params string[] features) =>
    CSharpParseOptions.Default.WithFeatures(
      features.Select(static f => new KeyValuePair<string, string>(f, "")).ToImmutableArray());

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

    // Act
    var (_, generatedSources) = SourceGeneratorTestHelpers.RunGenerator(
      sourceCode, Generator, parseOptions: ParseOptionsWith("updated-memory-safety-rules"));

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
  public void GenerateCode_WithMultipleFeatures_StillDetectsUpdatedMemorySafetyRules()
  {
    // Arrange — mirrors <Features>foo;updated-memory-safety-rules</Features>,
    // which breaks build_property.Features detection via .editorconfig (';' comments)
    var sourceCode = SourceGeneratorTestHelpers.CreateTestSource(
      "\"testlib\"", TestInterface, "TestClass");

    // Act
    var (_, generatedSources) = SourceGeneratorTestHelpers.RunGenerator(
      sourceCode, Generator, parseOptions: ParseOptionsWith("some-other-feature", "updated-memory-safety-rules"));

    // Assert
    var generatedCode = SourceGeneratorTestHelpers.GetGeneratedSource(generatedSources, "TestClass.TestProperty");
    Assert.That(generatedCode, Is.Not.Null);

    Assert.That(generatedCode, Does.Not.Contain("unsafe class"));
    Assert.That(generatedCode, Does.Contain("private sealed class"));
  }

  [Test]
  public void GenerateCode_WithOtherFeaturesOnly_EmitsLegacyUnsafeClass()
  {
    // Arrange
    var sourceCode = SourceGeneratorTestHelpers.CreateTestSource(
      "\"testlib\"", TestInterface, "TestClass");

    // Act
    var (_, generatedSources) = SourceGeneratorTestHelpers.RunGenerator(
      sourceCode, Generator, parseOptions: ParseOptionsWith("some-other-feature"));

    // Assert
    var generatedCode = SourceGeneratorTestHelpers.GetGeneratedSource(generatedSources, "TestClass.TestProperty");
    Assert.That(generatedCode, Is.Not.Null);

    Assert.That(generatedCode, Does.Contain("private sealed unsafe class"));
  }
}
