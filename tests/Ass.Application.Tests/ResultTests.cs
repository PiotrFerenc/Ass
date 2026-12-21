using Ass.Application.Common;
using Ass.Domain.Common;

namespace Ass.Application.Tests;

/// <summary>The Result/Error types of Ass.Domain and the pipeline helper that builds failures for them.</summary>
public class ResultTests
{
    private static readonly Error Boom = Error.Of("x.fail", "it broke");

    [Fact]
    public void Error_has_value_equality_and_renders_code_and_message()
    {
        Assert.Equal(new Error("x.fail", "it broke"), Boom);
        Assert.NotEqual(Error.Of("x.fail", "other"), Boom);
        Assert.NotEqual(Error.Of("y.fail", "it broke"), Boom);
        Assert.Equal("x.fail: it broke", Boom.ToString());
    }

    [Fact]
    public void Untyped_result_is_either_success_or_failure()
    {
        var ok = Result.Ok();
        Assert.True(ok.IsSuccess);
        Assert.False(ok.IsFailure);
        Assert.Null(ok.Error);

        var failed = Result.Fail("x.fail", "it broke");
        Assert.False(failed.IsSuccess);
        Assert.True(failed.IsFailure);
        Assert.Equal(Boom, failed.Error);
        Assert.Same(Boom, Result.Fail(Boom).Error);

        Assert.Equal(Result.Ok(), ok);
        Assert.Equal(Result.Fail(Boom), failed);
        Assert.NotEqual(ok, failed);
    }

    [Fact]
    public void Typed_result_carries_the_value_or_the_error()
    {
        var ok = Result<string>.Ok("v");
        Assert.True(ok.IsSuccess);
        Assert.False(ok.IsFailure);
        Assert.Null(ok.Error);
        Assert.Equal("v", ok.Value);

        var failed = Result<string>.Fail("x.fail", "it broke");
        Assert.True(failed.IsFailure);
        Assert.False(failed.IsSuccess);
        Assert.Equal(Boom, failed.Error);
        Assert.Same(Boom, Result<string>.Fail(Boom).Error);
    }

    [Fact]
    public void Reading_the_value_of_a_failure_throws_and_names_the_error()
    {
        var failed = Result<int>.Fail(Boom);
        var ex = Assert.Throws<InvalidOperationException>(() => failed.Value);
        Assert.Contains("x.fail: it broke", ex.Message);
    }

    [Fact]
    public void A_value_converts_implicitly_to_a_successful_result()
    {
        Result<int> r = 5;
        Assert.True(r.IsSuccess);
        Assert.Equal(5, r.Value);
        Assert.Equal(Result<int>.Ok(5), r);
        Assert.NotEqual(Result<int>.Ok(6), r);
    }

    [Fact]
    public void Map_transforms_a_success_and_passes_a_failure_through_without_calling_the_function()
    {
        Assert.Equal("5!", Result<int>.Ok(5).Map(i => i + "!").Value);

        var called = false;
        var mapped = Result<int>.Fail(Boom).Map(i => { called = true; return i.ToString(); });
        Assert.True(mapped.IsFailure);
        Assert.Same(Boom, mapped.Error);
        Assert.False(called);
    }

    [Fact]
    public void Pipeline_failures_are_built_for_both_result_shapes()
    {
        var plain = ResultFactory.Fail<Result>(Boom);
        Assert.Same(Boom, plain.Error);

        var typed = ResultFactory.Fail<Result<string>>(Boom);
        Assert.True(typed.IsFailure);
        Assert.Same(Boom, typed.Error);
    }

    [Fact]
    public void A_response_type_that_is_not_a_result_cannot_be_failed()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => ResultFactory.Fail<string>(Boom));
        Assert.Contains("System.String", ex.Message);
        Assert.Throws<InvalidOperationException>(() => ResultFactory.Fail<List<int>>(Boom));
    }

    [Fact]
    public void The_error_of_a_response_is_read_for_results_and_absent_for_anything_else()
    {
        Assert.Same(Boom, ResultFactory.ErrorOf(Result.Fail(Boom)));
        Assert.Null(ResultFactory.ErrorOf(Result.Ok()));
        Assert.Same(Boom, ResultFactory.ErrorOf(Result<int>.Fail(Boom)));
        Assert.Null(ResultFactory.ErrorOf(Result<int>.Ok(1)));
        Assert.Null(ResultFactory.ErrorOf("not a result"));
        Assert.Null(ResultFactory.ErrorOf<string?>(null));
    }
}
