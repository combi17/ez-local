using EasyModels.Models;
using EasyModels.Services;

namespace EasyModels.Tests;

public class ApiKeyTests
{
    [Fact]
    public void New_keys_are_random_and_url_safe()
    {
        var a = ApiKeys.NewKey();
        var b = ApiKeys.NewKey();
        Assert.NotEqual(a, b);
        Assert.Equal(3 + 43, a.Length);
        Assert.Matches("^ez-[A-Za-z0-9_-]{43}$", a);
    }

    [Fact]
    public void A_missing_variable_is_created_once_and_never_overwritten()
    {
        var name = "EZ_TEST_KEY_" + Guid.NewGuid().ToString("N")[..8];
        try
        {
            var p = new Preset { Kind = EngineKind.Strata };
            p.Strata.ApiKeyEnv = name;
            Assert.Equal([name], ApiKeys.Missing([p]));
            Assert.True(ApiKeys.CreateIfMissing(name));
            var first = EnvVars.Get(name);
            Assert.NotNull(first);
            Assert.False(ApiKeys.CreateIfMissing(name));
            Assert.Equal(first, EnvVars.Get(name));
            Assert.Empty(ApiKeys.Missing([p]));
        }
        finally
        {
            Environment.SetEnvironmentVariable(name, null, EnvironmentVariableTarget.User);
            Environment.SetEnvironmentVariable(name, null);
        }
    }
}
