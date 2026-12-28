using Ass.Application.Common;
using Ass.Application.Features.Code;

namespace Ass.Application.Tests;

public class SymbolQueryTests
{
    [Theory]
    [InlineData("Foo", "Foo")]
    [InlineData(" Foo , Bar,,Foo ", "Foo|Bar")]
    [InlineData("Place(Order, int), Map<K, List<V>>, Shop.Order.Place()", "Place|Map|Shop.Order.Place")]
    public async Task Query_is_split_at_commas_outside_of_brackets(string query, string expected)
    {
        var h = new TestHost();
        Assert.True((await h.Mediator.Send(new FindSymbolsQuery(query, "Class", "src", true))).IsSuccess);
        var search = Assert.Single(h.Nav.Searches);
        Assert.Equal(expected.Split('|'), search.Names);
        Assert.Equal(("class", "src", true), (search.Kind, search.Path, search.IncludeCode));
    }

    [Theory]
    [InlineData("tests/A.cs", true)]
    [InlineData("src/Shop.Tests/A.cs", true)]
    [InlineData("src\\ShopTest\\A.cs", true)]
    [InlineData("src/Shop/OrderTests.cs", true)]
    [InlineData("src/Shop.Tests.Common/A.cs", true)]
    [InlineData("src/Shop/Testing/TestRunner.cs", false)]
    [InlineData("src/Contests/A.cs", false)]
    [InlineData("src/latest/A.cs", false)]
    public void Test_code_is_recognised_by_its_path(string path, bool expected) => Assert.Equal(expected, TestCode.IsTest(path));
}
