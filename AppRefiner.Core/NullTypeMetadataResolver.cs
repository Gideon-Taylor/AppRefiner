using PeopleCodeTypeInfo.Contracts;
using PeopleCodeTypeInfo.Inference;
using PeopleCodeTypeInfo.Types;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace AppRefiner
{
    /// <summary>The resolver without a database: no types resolve (fields are Any).</summary>
    public class NullTypeMetadataResolver : ITypeMetadataResolver
    {

        protected override TypeMetadata? GetTypeMetadataCore(string qualifiedName)
        {
            return null;
        }

        protected override Task<TypeMetadata?> GetTypeMetadataCoreAsync(string qualifiedName)
        {
            return Task.FromResult<TypeMetadata?>(null);
        }

        protected override TypeInfo GetFieldTypeCore(string fieldName)
        {
            // For testing purposes, return AnyTypeInfo
            return AnyTypeInfo.Instance;
        }

        protected override Task<TypeInfo> GetFieldTypeCoreAsync(string fieldName)
        {
            return Task.FromResult<TypeInfo>(AnyTypeInfo.Instance);
        }

        protected override List<string> GetClassesInPackageCore(string packagePath)
        {
            return new List<string>();
        }
    }
}
