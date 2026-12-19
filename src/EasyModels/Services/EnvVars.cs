namespace EasyModels.Services;

/// <summary>
/// Reads an environment variable from this process, then the user's and the machine's saved variables. A variable set
/// with setx after the app started is only in the saved ones, and the engine must still get it.
/// </summary>
public static class EnvVars
{
    public static string? Get(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        name = name.Trim();
        foreach (var target in new[] { EnvironmentVariableTarget.Process, EnvironmentVariableTarget.User, EnvironmentVariableTarget.Machine })
        {
            try
            {
                var v = Environment.GetEnvironmentVariable(name, target);
                if (!string.IsNullOrEmpty(v)) return v;
            }
            catch (System.Security.SecurityException) { }
        }
        return null;
    }
}
