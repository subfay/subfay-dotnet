// Deliberately outside the Subfay namespace: an app's own code can't write
// "Subfay.Instance" (the namespace wins the name lookup, error CS0234), so the
// README tells apps to use this alias. This file keeps that advice compiling.
using Subfay;
using SubfayClient = Subfay.Subfay;
using Xunit;

namespace SomeApp
{
    public class NamespaceClashTests
    {
        [Fact]
        public void Readme_alias_reaches_the_shared_instance()
        {
            Assert.Same(SubfayClient.Instance, global::Subfay.Subfay.Instance);
            Assert.Equal("1.1.0", SubfayClient.Version);
            Assert.Equal(SubfayExceptionType.NotConfigured, new SubfayException("x", SubfayExceptionType.NotConfigured).Type);
        }
    }
}
