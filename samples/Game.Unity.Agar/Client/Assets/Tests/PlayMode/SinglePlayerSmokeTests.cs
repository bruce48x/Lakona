#nullable enable

using System.Collections;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;
using NUnitAssert = NUnit.Framework.Assert;

namespace SampleClient.Gameplay.Tests
{
    public sealed class SinglePlayerSmokeTests
    {
        [UnityTest]
        public IEnumerator SinglePlayerStartsAndAdvancesWithoutAServer()
        {
            yield return SceneManager.LoadSceneAsync("Gameplay", LoadSceneMode.Single);
            yield return null;
            var game = Object.FindObjectOfType<DotArenaGame>();
            NUnitAssert.That(game, Is.Not.Null);
            game!.OnUiSinglePlayerSelected();

            var deadline = Time.realtimeSinceStartup + 15f;
            while (Time.realtimeSinceStartup < deadline)
            {
                var snapshot = game.BuildTestSnapshot();
                if (snapshot.LastWorldTick > 1 && snapshot.ViewCount > 0 && snapshot.LocalPlayerMass > 0)
                {
                    NUnitAssert.That(snapshot.IsControlConnected, Is.False);
                    yield break;
                }
                yield return null;
            }

            var last = game.BuildTestSnapshot();
            NUnitAssert.Fail($"Single player did not start. {last.Status}, tick {last.LastWorldTick}, views {last.ViewCount}");
        }
    }
}
