namespace Ass.Application.Common;

/// <summary>
/// The one rule for "this source file is test code": a directory on its path is named like a test project (tests/, Shop.Tests/,
/// Shop.Tests.Common/) or the file like a test class (OrderTests.cs). It only orders results (production code first), so a cheap guess
/// from the path is enough.
/// </summary>
public static class TestCode
{
    /// <summary>True for a workspace-relative path (either separator) that names test code. "Testing" and "TestRunner" are product code.</summary>
    public static bool IsTest(string relativePath)
    {
        var segments = relativePath.Replace('\\', '/').Split('/');
        for (var i = 0; i < segments.Length; i++)
        {
            var isFile = i == segments.Length - 1;
            foreach (var part in (isFile ? Path.GetFileNameWithoutExtension(segments[i]) : segments[i]).Split('.', '_', '-'))
            {
                // Case matters for the suffix: "ShopTests" is a test project, "Contests" and "latest" are not.
                if (part.Equals("tests", StringComparison.OrdinalIgnoreCase) || part.Equals("test", StringComparison.OrdinalIgnoreCase)
                    || part.EndsWith("Tests", StringComparison.Ordinal) || part.EndsWith("Test", StringComparison.Ordinal)) return true;
            }
        }
        return false;
    }
}
