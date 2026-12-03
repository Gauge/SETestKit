using System;
using Xunit.Sdk;

namespace SETestKit.Testing
{
    /// <summary>
    /// A test of the behaviour the mod should have, for a known defect (listed in the mod's review or issues) that the
    /// mod still has. The body asserts the intended behaviour; while the defect is present those
    /// assertions fail and the test passes, so every open defect is proven, not just described.
    /// When a fix lands the body passes, and this fails with "looks fixed": drop the wrapper and
    /// the test becomes an ordinary regression test.
    ///
    /// Tag such tests [Trait("Defect", "R01")]:
    ///     dotnet test --filter Defect=R01      one defect
    ///     dotnet test --filter Defect!=none    every defect test
    /// </summary>
    public static class KnownDefect
    {
        public static void Expect(string id, Action intendedBehaviour)
        {
            try
            {
                intendedBehaviour();
            }
            catch (XunitException)
            {
                return; // an assertion of the intended behaviour failed: the defect reproduces
            }
            // any other exception propagates: a broken test must not pass as a reproduced defect
            throw new XunitException($"{id} looks fixed: the intended behaviour now holds. Remove KnownDefect.Expect from this test and mark {id} fixed where the mod lists its defects.");
        }
    }
}
