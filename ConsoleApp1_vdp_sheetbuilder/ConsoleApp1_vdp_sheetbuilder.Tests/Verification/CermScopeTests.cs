using ConsoleApp1_vdp_sheetbuilder.Services.Verification;

namespace ConsoleApp1_vdp_sheetbuilder.Tests.Verification;

public class CermScopeTests
{
    [Theory]
    [InlineData("/cerm", "/cerm/Weber/40x25/916202_612503/csv/x.csv", "job-1", "Weber/40x25")]
    [InlineData("/cerm/", "/cerm/Weber/40x25/x.csv", "job-1", "Weber/40x25")]
    [InlineData("/cerm", "/cerm/Weber/x.csv", "job-1", "job:job-1")]        // too shallow
    [InlineData("/cerm", "/elsewhere/a/b/c.csv", "job-1", "job:job-1")]       // outside root
    [InlineData("/cerm", "/cerm/../elsewhere/a/b/c.csv", "job-1", "job:job-1")] // escapes the root
    [InlineData("/cerm", "/cermx/a/b/c.csv", "job-1", "job:job-1")]           // sibling with a longer name
    [InlineData("/cerm", null, "job-1", "job:job-1")]
    [InlineData("/cerm", "", "job-1", "job:job-1")]
    [InlineData("", "/cerm/a/b/c.csv", "job-1", "job:job-1")]
    public void ScopeFor_(string root, string? csv, string jobId, string expected) =>
        Assert.Equal(expected, CermScope.For(root, csv, jobId));
}
