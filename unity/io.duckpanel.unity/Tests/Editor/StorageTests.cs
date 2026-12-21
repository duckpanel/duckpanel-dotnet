using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using NUnit.Framework;
using UnityEngine;

namespace Duckpanel.Unity.Tests
{
    public class StorageTests
    {
        [Test]
        public void InitStoresConsentUnderPersistentDataPath()
        {
            var key = Guid.NewGuid().ToString("N");
            using var hash = SHA256.Create();
            var file = BitConverter.ToString(hash.ComputeHash(Encoding.UTF8.GetBytes(key))) + ".json";
            var path = Path.Combine(Application.persistentDataPath, "duckpanel", file);
            try
            {
                var client = DuckpanelUnity.Init(key, new DuckpanelOptions());
                try { client.OptOut(); }
                finally { client.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
                StringAssert.Contains("\"OptedOut\":true", File.ReadAllText(path));
            }
            finally { File.Delete(path); }
        }

        [Test]
        public void CoreAssemblyMatchesPackageVersion()
        {
            Assert.AreEqual(new Version(0, 1, 0, 0), typeof(DuckpanelClient).Assembly.GetName().Version);
        }
    }
}
