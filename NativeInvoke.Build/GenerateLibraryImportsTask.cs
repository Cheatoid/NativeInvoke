using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Build.Framework;
using Microsoft.Build.Utilities;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using NativeInvoke.Generator;

namespace NativeInvoke.Build;

public sealed class GenerateLibraryImportsTask : Task
{
  private static readonly Regex LibraryImportOption = new(
    @"\bUseLibraryImport\s*=",
    RegexOptions.Compiled | RegexOptions.CultureInvariant);

  [Required]
  public ITaskItem[] Sources { get; set; } = Array.Empty<ITaskItem>();

  [Required]
  public ITaskItem[] References { get; set; } = Array.Empty<ITaskItem>();

  [Required]
  public string OutputDirectory { get; set; } = string.Empty;

  public string? LanguageVersion { get; set; }
  public string? DefineConstants { get; set; }
  public string? Features { get; set; }

  [Output]
  public ITaskItem[] GeneratedFiles { get; private set; } = Array.Empty<ITaskItem>();

  public override bool Execute()
  {
    try
    {
      var sourcePaths = Sources
        .Select(static item => item.GetMetadata("FullPath"))
        .Where(File.Exists)
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .ToArray();
      var referencePaths = References
        .Select(static item => item.GetMetadata("FullPath"))
        .Where(File.Exists)
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .ToArray();

      if (!sourcePaths.Any(path => LibraryImportOption.IsMatch(File.ReadAllText(path))))
      {
        GeneratedFiles = Array.Empty<ITaskItem>();
        return true;
      }

      var parseOptions = CreateParseOptions();
      var syntaxTrees = sourcePaths
        .Select(path => CSharpSyntaxTree.ParseText(File.ReadAllText(path), parseOptions, path))
        .ToArray();
      var metadataReferences = referencePaths
        .Select(static path => MetadataReference.CreateFromFile(path))
        .ToArray();
      var compilation = CSharpCompilation.Create(
        "NativeInvoke.LibraryImportGeneration",
        syntaxTrees,
        metadataReferences,
        new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true));

      var generator = new NativeImportGenerator(libraryImportMode: true);
      GeneratorDriver driver = CSharpGeneratorDriver.Create(
        generators: new[] { generator.AsSourceGenerator() },
        parseOptions: parseOptions);
      var runResult = driver.RunGenerators(compilation).GetRunResult();
      var diagnostics = runResult.Diagnostics;
      foreach (var diagnostic in diagnostics)
      {
        var message = diagnostic.ToString();
        if (diagnostic.Severity == DiagnosticSeverity.Error)
        {
          Log.LogError(message);
        }
        else if (diagnostic.Severity == DiagnosticSeverity.Warning)
        {
          Log.LogWarning(message);
        }
      }

      if (diagnostics.Any(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error))
      {
        return false;
      }

      var generatedSources = runResult.Results
        .SelectMany(static result => result.GeneratedSources)
        .Select(static source => source.SourceText.ToString())
        .ToArray();
      Directory.CreateDirectory(OutputDirectory);
      GeneratedFiles = generatedSources
        .Select((source, index) => WriteGeneratedFile(source, index))
        .ToArray();
      return true;
    }
    catch (Exception exception)
    {
      Log.LogErrorFromException(exception, showStackTrace: true);
      return false;
    }
  }

  private ITaskItem WriteGeneratedFile(string source, int index)
  {
    var filePath = Path.Combine(OutputDirectory, $"NativeInvoke.LibraryImports.{index:D4}.g.cs");
    var encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
    if (!File.Exists(filePath) || !string.Equals(File.ReadAllText(filePath), source, StringComparison.Ordinal))
    {
      File.WriteAllText(filePath, source, encoding);
    }
    return new TaskItem(filePath);
  }

  private CSharpParseOptions CreateParseOptions()
  {
    var languageVersion = Microsoft.CodeAnalysis.CSharp.LanguageVersion.Latest;
    if (!string.IsNullOrWhiteSpace(LanguageVersion) &&
        LanguageVersionFacts.TryParse(LanguageVersion, out var parsedVersion))
    {
      languageVersion = parsedVersion;
    }

    var symbols = (DefineConstants ?? string.Empty)
      .Split(new[] { ';', ',' }, StringSplitOptions.RemoveEmptyEntries)
      .Select(static symbol => symbol.Trim())
      .Where(static symbol => symbol.Length > 0);
    var parseOptions = new CSharpParseOptions(languageVersion, preprocessorSymbols: symbols);
    var features = ParseFeatures(Features);
    return features.Count == 0 ? parseOptions : parseOptions.WithFeatures(features);
  }

  private static IReadOnlyDictionary<string, string> ParseFeatures(string? featureList)
  {
    var features = new Dictionary<string, string>(StringComparer.Ordinal);
    foreach (var feature in (featureList ?? string.Empty).Split(new[] { ';', ',' }, StringSplitOptions.RemoveEmptyEntries))
    {
      var separator = feature.IndexOf('=');
      var key = (separator < 0 ? feature : feature.Substring(0, separator)).Trim();
      if (key.Length == 0) continue;
      var value = separator < 0 ? string.Empty : feature.Substring(separator + 1).Trim();
      features[key] = value;
    }
    return features;
  }
}
