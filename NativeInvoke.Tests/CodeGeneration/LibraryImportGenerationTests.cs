using NativeInvoke.Tests.Helpers;

namespace NativeInvoke.Tests.CodeGeneration;

[TestFixture]
public class LibraryImportGenerationTests
{
  [Test]
  public void GenerateCode_LibraryImportMode_EmitsLibraryImportDeclarations()
  {
    var source = SourceGeneratorTestHelpers.CreateTestSource(
      "\"testlib\", UseLibraryImport = true",
      "[NativeImportMethod] int Add(int left, int right);");

    var (_, generatedSources) = SourceGeneratorTestHelpers.RunGenerator(
      source,
      new NativeImportGenerator(libraryImportMode: true));

    var generatedCode = SourceGeneratorTestHelpers.GetGeneratedSource(generatedSources, "TestClass.TestProperty");
    Assert.That(generatedCode, Is.Not.Null);
    Assert.That(generatedCode, Does.Contain("[global::System.Runtime.InteropServices.LibraryImport(\"testlib\", EntryPoint = \"Add\")]"));
    Assert.That(generatedCode, Does.Contain("internal static partial int __Import_0(int left, int right);"));
    Assert.That(generatedCode, Does.Not.Contain("delegate*"));
  }

  [Test]
  public void GenerateCode_DefaultMode_SkipsLibraryImportDeclarations()
  {
    var source = SourceGeneratorTestHelpers.CreateTestSource(
      "\"testlib\", UseLibraryImport = true",
      "[NativeImportMethod] int Add(int left, int right);");

    var (_, generatedSources) = SourceGeneratorTestHelpers.RunGenerator(source, new NativeImportGenerator());

    Assert.That(generatedSources, Is.Empty);
  }

  [Test]
  public void GenerateCode_LibraryImportMode_ReportsUnsupportedGenericMethods()
  {
    var source = SourceGeneratorTestHelpers.CreateTestSource(
      "\"testlib\", UseLibraryImport = true",
      "[NativeImportMethod] T Echo<T>(T value) where T : unmanaged;");

    var diagnostics = SourceGeneratorTestHelpers.GetGeneratorDiagnostics(
      SourceGeneratorTestHelpers.CreateCompilation(source),
      new NativeImportGenerator(libraryImportMode: true));

    Assert.That(diagnostics.Select(static diagnostic => diagnostic.Id), Does.Contain("NINVK008"));
  }
}
