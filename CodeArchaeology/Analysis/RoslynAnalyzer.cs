using System.Collections.Concurrent;
using System.Threading;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using CodeArchaeology.Models;

namespace CodeArchaeology.Analysis;

/// <summary>
/// Roslyn SyntaxTree 기반 C# 정적 분석기 — <see cref="IAnalyzer"/> 구현체.
/// SemanticModel 없이 SyntaxWalker만 사용하므로 컴파일 없이 빠르게 분석된다.
/// </summary>
/// <remarks>
/// 분석 3단계:
/// 1. 모든 파일 파싱 → TypeWalker로 노드(타입) 수집
/// 2. partial class 병합 — 동일 FullName 노드를 단일 노드로 통합
/// 3. 알려진 타입 집합 확정 후 의존성 엣지 추출 (프로젝트 내부 타입만)
/// </remarks>
public class RoslynAnalyzer : IAnalyzer
{
    /// <inheritdoc/>
    public AnalysisResult Analyze(IReadOnlyList<string> filePaths, IProgress<(int Current, int Total)>? progress = null)
    {
        var result  = new AnalysisResult();
        var total   = filePaths.Count;
        var current = 0;

        // 스레드 안전 컬렉션 — 병렬 파싱 결과 수집
        var walkerBag = new System.Collections.Concurrent.ConcurrentBag<TypeWalker>();
        var errorBag  = new System.Collections.Concurrent.ConcurrentBag<string>();
        var nodeBag   = new System.Collections.Concurrent.ConcurrentBag<TypeNode>();

        // 1단계: 모든 파일에서 노드(타입) 수집 — CPU 코어 수만큼 병렬 파싱
        Parallel.ForEach(filePaths,
            new ParallelOptions { MaxDegreeOfParallelism = Environment.ProcessorCount },
            filePath =>
        {
            try
            {
                var code = File.ReadAllText(filePath);
                var tree = CSharpSyntaxTree.ParseText(code);

                var diagnostics = tree.GetDiagnostics()
                    .Where(d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error)
                    .ToList();

                if (diagnostics.Count > 0)
                    errorBag.Add($"{Path.GetFileName(filePath)}: 문법 오류 {diagnostics.Count}건");

                var root   = tree.GetCompilationUnitRoot();
                var walker = new TypeWalker(filePath);
                walker.Visit(root);
                walkerBag.Add(walker);
                foreach (var node in walker.Nodes)
                    nodeBag.Add(node);
            }
            catch (Exception ex)
            {
                errorBag.Add($"{Path.GetFileName(filePath)}: {ex.Message}");
            }
            finally
            {
                progress?.Report((Interlocked.Increment(ref current), total));
            }
        });

        // 병렬 수집 결과를 result로 집계
        result.Errors.AddRange(errorBag);
        result.Nodes.AddRange(nodeBag);
        var walkers = walkerBag.ToList();

        // 2단계: partial class 병합 — 동일 FullName 노드를 하나로 합산
        // (FieldCount/MethodCount는 파일별 선언 합계, FilePath는 첫 번째 파일 기준)
        var mergedNodes = result.Nodes
            .GroupBy(n => n.FullName)
            .Select(g => new TypeNode
            {
                Name = g.First().Name,
                Namespace = g.First().Namespace,
                FilePath = g.First().FilePath,
                Kind = g.First().Kind,
                FieldCount = g.Sum(n => n.FieldCount),
                MethodCount = g.Sum(n => n.MethodCount),
                FieldNames = g.SelectMany(n => n.FieldNames).ToList(),
                MethodNames = g.SelectMany(n => n.MethodNames).ToList()
            })
            .ToList();
        result.Nodes.Clear();
        result.Nodes.AddRange(mergedNodes);

        // 3단계: 수집된 타입 목록 확정 후 엣지 추출 (내부 타입끼리만)
        var nameToFullName = result.Nodes
            .GroupBy(n => n.Name)
            .ToDictionary(g => g.Key, g => g.First().FullName);
        foreach (var walker in walkers)
        {
            result.Edges.AddRange(walker.GetEdges(nameToFullName));
        }

        return result;
    }
}

internal class TypeWalker : CSharpSyntaxWalker
{
    private readonly string _filePath;
    private string _currentNamespace = string.Empty;
    private string? _currentTypeFullName;

    public List<TypeNode> Nodes { get; } = new();

    // 엣지 추출을 위해 (소스 FullName, 클래스 선언) 쌍 보관
    private readonly List<(string SourceFullName, ClassDeclarationSyntax Syntax)> _classDeclarations = new();

    // 필드 의존성: (소스 FullName, 필드타입 단순이름) 쌍
    private readonly List<(string SourceFullName, string FieldTypeName)> _fieldDependencies = new();

    public TypeWalker(string filePath)
    {
        _filePath = filePath;
    }

    public override void VisitNamespaceDeclaration(NamespaceDeclarationSyntax node)
    {
        _currentNamespace = node.Name.ToString();
        base.VisitNamespaceDeclaration(node);
        _currentNamespace = string.Empty;
    }

    public override void VisitFileScopedNamespaceDeclaration(FileScopedNamespaceDeclarationSyntax node)
    {
        _currentNamespace = node.Name.ToString();
        base.VisitFileScopedNamespaceDeclaration(node);
        _currentNamespace = string.Empty;
    }

    public override void VisitClassDeclaration(ClassDeclarationSyntax node)
    {
        Nodes.Add(new TypeNode
        {
            Name = node.Identifier.Text,
            Namespace = _currentNamespace,
            FilePath = _filePath,
            Kind = TypeKind.Class,
            FieldCount = node.Members.OfType<FieldDeclarationSyntax>().Count(),
            MethodCount = node.Members.OfType<MethodDeclarationSyntax>().Count(),
            FieldNames = node.Members.OfType<FieldDeclarationSyntax>()
                .SelectMany(f => f.Declaration.Variables.Select(v => v.Identifier.Text))
                .ToList(),
            MethodNames = node.Members.OfType<MethodDeclarationSyntax>()
                .Select(m => m.Identifier.Text)
                .ToList()
        });

        var fullName = string.IsNullOrEmpty(_currentNamespace)
            ? node.Identifier.Text
            : $"{_currentNamespace}.{node.Identifier.Text}";
        _classDeclarations.Add((fullName, node));
        _currentTypeFullName = fullName;
        base.VisitClassDeclaration(node);
        _currentTypeFullName = null;
    }

    public override void VisitFieldDeclaration(FieldDeclarationSyntax node)
    {
        if (_currentTypeFullName == null)
        {
            base.VisitFieldDeclaration(node);
            return;
        }

        var typeName = ExtractTypeName(node.Declaration.Type);
        if (typeName != null)
        {
            _fieldDependencies.Add((_currentTypeFullName, typeName));
        }

        base.VisitFieldDeclaration(node);
    }

    private static string? ExtractTypeName(TypeSyntax typeSyntax)
    {
        return typeSyntax switch
        {
            // int, string 등 빌트인 타입은 스킵
            PredefinedTypeSyntax => null,
            // List<OrderService> → "OrderService" (GenericNameSyntax는 SimpleNameSyntax 서브타입이라 먼저 처리)
            GenericNameSyntax generic => generic.TypeArgumentList.Arguments
                .Select(ExtractTypeName)
                .FirstOrDefault(n => n != null),
            // OrderService → "OrderService"
            SimpleNameSyntax simple => simple.Identifier.Text,
            // Models.OrderService → "OrderService"
            QualifiedNameSyntax qualified => qualified.Right.Identifier.Text,
            // OrderService? → "OrderService"
            NullableTypeSyntax nullable => ExtractTypeName(nullable.ElementType),
            // OrderService[] → "OrderService"
            ArrayTypeSyntax array => ExtractTypeName(array.ElementType),
            _ => null
        };
    }

    public IEnumerable<DependencyEdge> GetEdges(Dictionary<string, string> nameToFullName)
    {
        // 상속/인터페이스 엣지 — Source/Target 모두 FullName 사용
        foreach (var (sourceFullName, classNode) in _classDeclarations)
        {
            if (classNode.BaseList == null) continue;

            foreach (var baseType in classNode.BaseList.Types)
            {
                var targetName = baseType.Type switch
                {
                    SimpleNameSyntax simple => simple.Identifier.Text,
                    QualifiedNameSyntax qualified => qualified.Right.Identifier.Text,
                    _ => null
                };

                if (targetName == null || !nameToFullName.TryGetValue(targetName, out var targetFullName)) continue;

                // 대상이 interface면 InterfaceImpl, 아니면 Inheritance
                var edgeType = targetName.StartsWith("I") && char.IsUpper(targetName.ElementAtOrDefault(1))
                    ? EdgeType.InterfaceImpl
                    : EdgeType.Inheritance;

                yield return new DependencyEdge
                {
                    Source = sourceFullName,
                    Target = targetFullName,
                    Type = edgeType
                };
            }
        }

        // 필드 의존성 엣지 (내부 타입끼리만, 자기 자신 제외, 중복 제거)
        var seen = new HashSet<(string, string)>();
        foreach (var (sourceFullName, fieldTypeName) in _fieldDependencies)
        {
            if (!nameToFullName.TryGetValue(fieldTypeName, out var targetFullName)) continue;
            if (sourceFullName == targetFullName) continue;

            var pair = (sourceFullName, targetFullName);
            if (!seen.Add(pair)) continue;

            yield return new DependencyEdge
            {
                Source = sourceFullName,
                Target = targetFullName,
                Type = EdgeType.FieldDependency
            };
        }
    }

    public override void VisitInterfaceDeclaration(InterfaceDeclarationSyntax node)
    {
        Nodes.Add(new TypeNode
        {
            Name        = node.Identifier.Text,
            Namespace   = _currentNamespace,
            FilePath    = _filePath,
            Kind        = TypeKind.Interface,
            MethodCount = node.Members.OfType<MethodDeclarationSyntax>().Count(),
            MethodNames = node.Members.OfType<MethodDeclarationSyntax>()
                .Select(m => m.Identifier.Text).ToList()
        });
        base.VisitInterfaceDeclaration(node);
    }

    public override void VisitStructDeclaration(StructDeclarationSyntax node)
    {
        Nodes.Add(new TypeNode
        {
            Name        = node.Identifier.Text,
            Namespace   = _currentNamespace,
            FilePath    = _filePath,
            Kind        = TypeKind.Struct,
            FieldCount  = node.Members.OfType<FieldDeclarationSyntax>().Count(),
            MethodCount = node.Members.OfType<MethodDeclarationSyntax>().Count(),
            FieldNames  = node.Members.OfType<FieldDeclarationSyntax>()
                .SelectMany(f => f.Declaration.Variables.Select(v => v.Identifier.Text)).ToList(),
            MethodNames = node.Members.OfType<MethodDeclarationSyntax>()
                .Select(m => m.Identifier.Text).ToList()
        });

        _currentTypeFullName = string.IsNullOrEmpty(_currentNamespace)
            ? node.Identifier.Text
            : $"{_currentNamespace}.{node.Identifier.Text}";
        base.VisitStructDeclaration(node);
        _currentTypeFullName = null;
    }

    public override void VisitRecordDeclaration(RecordDeclarationSyntax node)
    {
        Nodes.Add(new TypeNode
        {
            Name        = node.Identifier.Text,
            Namespace   = _currentNamespace,
            FilePath    = _filePath,
            Kind        = TypeKind.Record,
            FieldCount  = node.Members.OfType<FieldDeclarationSyntax>().Count(),
            MethodCount = node.Members.OfType<MethodDeclarationSyntax>().Count(),
            FieldNames  = node.Members.OfType<FieldDeclarationSyntax>()
                .SelectMany(f => f.Declaration.Variables.Select(v => v.Identifier.Text)).ToList(),
            MethodNames = node.Members.OfType<MethodDeclarationSyntax>()
                .Select(m => m.Identifier.Text).ToList()
        });

        _currentTypeFullName = string.IsNullOrEmpty(_currentNamespace)
            ? node.Identifier.Text
            : $"{_currentNamespace}.{node.Identifier.Text}";
        base.VisitRecordDeclaration(node);
        _currentTypeFullName = null;
    }

    public override void VisitEnumDeclaration(EnumDeclarationSyntax node)
    {
        Nodes.Add(new TypeNode
        {
            Name      = node.Identifier.Text,
            Namespace = _currentNamespace,
            FilePath  = _filePath,
            Kind      = TypeKind.Enum
        });
        base.VisitEnumDeclaration(node);
    }
}
