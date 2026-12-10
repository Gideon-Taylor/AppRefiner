using AppRefiner.Database;
using AppRefiner.Database.SqlProxy;

namespace AppRefiner.Metadata
{
    /// <summary>Finds the SQL proxy attached to App Designer, which runs %Metadata programs in its session.</summary>
    public static class MetadataRunner
    {
        /// <summary>The attached proxy, or null with why not in <paramref name="failure"/>.</summary>
        public static SqlProxy? GetProxy(AppDesignerProcess appDesigner, out string failure)
        {
            failure = string.Empty;
            if (appDesigner.DataManager is not SqlProxyDataManager manager || !manager.IsConnected)
            {
                failure = "AppRefiner isn't connected through App Designer's session (SQL proxy). Connect to the database that way first.";
                return null;
            }
            if (manager.Connection is not SqlProxyDbConnection connection || connection.Proxy is not { IsAttached: true } proxy)
            {
                failure = "The SQL proxy isn't attached to App Designer.";
                return null;
            }
            return proxy;
        }
    }
}
