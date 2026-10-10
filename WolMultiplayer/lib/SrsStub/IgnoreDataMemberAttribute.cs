// Minimal net35 stand-in for System.Runtime.Serialization's IgnoreDataMemberAttribute.
// See the csproj comment: this exists solely so LiteNetLib's NetSerializer reflection
// path (reached unconditionally from NetManager's constructor via NatPunchModule)
// can resolve the attribute type on the game's .NET 3.5 Mono.

#pragma warning disable 1591

namespace System.Runtime.Serialization
{
    [AttributeUsage(AttributeTargets.All, Inherited = false)]
    public sealed class IgnoreDataMemberAttribute : Attribute
    {
        public IgnoreDataMemberAttribute() { }
    }
}
