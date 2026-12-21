using Ass.Application.Abstractions;
using Ass.Application.Features.Refactoring;
using Ass.Application.Models;
using Ass.Domain.Common;

namespace Ass.Application.Tests;

public class GeneratorFeatureTests
{
    private static readonly SymbolRef Type = new("src/Foo.cs", 3, 14, null);

    /// <summary>Records what each generator was asked for; fails with <see cref="Fail"/> when it is set.</summary>
    private sealed class RecordingGenerators : ICodeGenerators
    {
        public Error? Fail { get; set; }
        public List<object?[]> Calls { get; } = [];
        private Task<Result<RefactoringPreview>> P(string id, params object?[] args)
        {
            Calls.Add([id, .. args]);
            return Task.FromResult(Fail is null ? Result<RefactoringPreview>.Ok(new RefactoringPreview(id, "d", [])) : Result<RefactoringPreview>.Fail(Fail));
        }
        public Task<Result<RefactoringPreview>> PreviewImplementInterfaceAsync(SymbolRef type, string interfaceName, bool explicitImplementation, CancellationToken ct) => P("implement", type, interfaceName, explicitImplementation);
        public Task<Result<RefactoringPreview>> PreviewGenerateConstructorAsync(SymbolRef type, IReadOnlyList<string>? members, bool nullChecks, CancellationToken ct) => P("ctor", type, members, nullChecks);
        public Task<Result<RefactoringPreview>> PreviewAddNullChecksAsync(string path, int? line, string? methodName, string? typeName, CancellationToken ct) => P("nullchecks", path, line, methodName, typeName);
        public Task<Result<RefactoringPreview>> PreviewConvertToPrimaryConstructorAsync(SymbolRef type, CancellationToken ct) => P("primary", type);
    }

    [Fact]
    public async Task Implement_interface_passes_the_request_to_the_port()
    {
        var port = new RecordingGenerators();
        var r = await new PreviewImplementInterfaceHandler(port).Handle(new PreviewImplementInterfaceQuery(Type, "IDisposable", true), default);
        Assert.Equal("implement", r.Value.PreviewId);
        Assert.Equal(["implement", Type, "IDisposable", true], Assert.Single(port.Calls));
    }

    [Fact]
    public async Task Generate_constructor_passes_members_and_the_null_check_flag()
    {
        var port = new RecordingGenerators();
        string[] members = ["_a", "B"];
        var r = await new PreviewGenerateConstructorHandler(port).Handle(new PreviewGenerateConstructorQuery(Type, members, true), default);
        Assert.Equal("ctor", r.Value.PreviewId);
        Assert.Equal(["ctor", Type, members, true], Assert.Single(port.Calls));

        await new PreviewGenerateConstructorHandler(port).Handle(new PreviewGenerateConstructorQuery(Type, null, false), default);
        Assert.Equal(["ctor", Type, null, false], port.Calls[1]);
    }

    [Fact]
    public async Task Add_null_checks_passes_path_line_method_and_type()
    {
        var port = new RecordingGenerators();
        var r = await new PreviewAddNullChecksHandler(port).Handle(new PreviewAddNullChecksQuery("src/Foo.cs", 12, "Run", "Foo"), default);
        Assert.Equal("nullchecks", r.Value.PreviewId);
        Assert.Equal(["nullchecks", "src/Foo.cs", 12, "Run", "Foo"], Assert.Single(port.Calls));
    }

    [Fact]
    public async Task Convert_to_primary_constructor_passes_the_type()
    {
        var port = new RecordingGenerators();
        var r = await new PreviewConvertToPrimaryConstructorHandler(port).Handle(new PreviewConvertToPrimaryConstructorQuery(Type), default);
        Assert.Equal("primary", r.Value.PreviewId);
        Assert.Equal(["primary", Type], Assert.Single(port.Calls));
    }

    [Fact]
    public async Task A_failure_of_the_port_is_returned_unchanged_by_every_handler()
    {
        var boom = Error.Of("refactoring.unsupported", "partial type");
        var port = new RecordingGenerators { Fail = boom };
        Assert.Same(boom, (await new PreviewImplementInterfaceHandler(port).Handle(new(Type, "I", false), default)).Error);
        Assert.Same(boom, (await new PreviewGenerateConstructorHandler(port).Handle(new(Type, null, false), default)).Error);
        Assert.Same(boom, (await new PreviewAddNullChecksHandler(port).Handle(new("a.cs", 1, null, null), default)).Error);
        Assert.Same(boom, (await new PreviewConvertToPrimaryConstructorHandler(port).Handle(new(Type), default)).Error);
        Assert.Equal(4, port.Calls.Count);
    }

    [Fact]
    public async Task Each_query_is_routed_to_its_own_generator()
    {
        var m = new TestHost().Mediator;
        Assert.Equal("g1", (await m.Send(new PreviewImplementInterfaceQuery(Type, "IDisposable", false))).Value.PreviewId);
        Assert.Equal("g2", (await m.Send(new PreviewGenerateConstructorQuery(Type, null, false))).Value.PreviewId);
        Assert.Equal("g3", (await m.Send(new PreviewAddNullChecksQuery("src/Foo.cs", null, "Run", null))).Value.PreviewId);
        Assert.Equal("g4", (await m.Send(new PreviewConvertToPrimaryConstructorQuery(Type))).Value.PreviewId);
    }

    [Fact]
    public void Implement_interface_needs_a_symbol_and_an_interface_name()
    {
        Assert.Null(new PreviewImplementInterfaceQuery(Type, "IDisposable", false).Validate());
        Assert.Null(new PreviewImplementInterfaceQuery(new SymbolRef(null, null, null, "N.Foo"), "System.IComparable<Foo>", true).Validate());
        Assert.NotNull(new PreviewImplementInterfaceQuery(Type, " ", false).Validate());
        Assert.NotNull(new PreviewImplementInterfaceQuery(Type, "I\0", false).Validate());
        Assert.NotNull(new PreviewImplementInterfaceQuery(new SymbolRef(null, null, null, null), "IDisposable", false).Validate());
    }

    [Fact]
    public void Constructor_generators_need_a_symbol()
    {
        var none = new SymbolRef(null, null, null, null);
        Assert.Null(new PreviewGenerateConstructorQuery(Type, ["a"], false).Validate());
        Assert.NotNull(new PreviewGenerateConstructorQuery(none, null, false).Validate());
        Assert.Null(new PreviewConvertToPrimaryConstructorQuery(Type).Validate());
        Assert.NotNull(new PreviewConvertToPrimaryConstructorQuery(none).Validate());
    }

    [Theory]
    [InlineData("a.cs", 3, null, null, true)]
    [InlineData("a.cs", null, "Run", null, true)]
    [InlineData("a.cs", null, "Run", "Foo", true)]
    [InlineData("a.cs", null, null, null, false)]      // neither line nor method name
    [InlineData("a.cs", null, " ", "Foo", false)]      // a type name alone does not select a method
    [InlineData("", 3, null, null, false)]
    [InlineData("a.cs", 0, null, null, false)]
    [InlineData("a.cs", 3, "R\0", null, false)]
    [InlineData("a.cs", 3, null, "F\0", false)]
    public void Add_null_checks_needs_a_path_and_a_line_or_a_method_name(string path, int? line, string? method, string? type, bool valid) =>
        Assert.Equal(valid, new PreviewAddNullChecksQuery(path, line, method, type).Validate() is null);

    [Fact]
    public async Task An_invalid_generator_request_is_rejected_before_the_port()
    {
        var r = await new TestHost().Mediator.Send(new PreviewAddNullChecksQuery("a.cs", null, null, null));
        Assert.Equal("validation.invalid", r.Error!.Code);
        Assert.Contains("'Line' or 'MethodName'", r.Error.Message);
    }
}
