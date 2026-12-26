using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Xunit;

namespace MdbListSync.Tests;

/// <summary>
/// Runs sync_scenarios.json. "library" changes it while the plugin isn't
/// running, and "live" says so right after; with "unsent" that fails to send.
/// </summary>
public class SyncCoreScenarioTests
{
    public static TheoryData<string> Names()
    {
        var names = new TheoryData<string>();
        foreach (var scenario in SyncCoreWorld.Data["scenarios"]!.AsArray())
        {
            names.Add(scenario!["name"]!.ToString());
        }

        return names;
    }

    [Theory]
    [MemberData(nameof(Names))]
    public async Task Scenario(string name)
    {
        var scenario = SyncCoreWorld.Data["scenarios"]!.AsArray().Single(s => s!["name"]!.ToString() == name)!;
        var world = new SyncCoreWorld();
        var number = 0;
        foreach (var step in scenario["steps"]!.AsArray())
        {
            world.Time = world.Time.AddHours(1);
            await StepAsync(world, step!.AsObject(), $"step {++number}");
        }

        if ((bool?)scenario["loose"] == true)
        {
            return;
        }

        // Settled: two more syncs send and change nothing
        var before = world.State();
        for (var i = 0; i < 2; i++)
        {
            world.Time = world.Time.AddHours(1);
            Assert.Empty(await world.SyncAsync());
            Assert.Equal(before, world.State());
        }
    }

    private static async Task StepAsync(SyncCoreWorld world, JsonObject step, string where)
    {
        var name = step.First(field => field.Key != "added").Key;
        var value = step[name]!;
        switch (name)
        {
            case "library":
                world.Library.Update(value.AsObject());
                break;
            case "restore":
                world.Library.Restore(value.ToString());
                break;
            case "mdblist":
                foreach (var (title, changes) in value.AsObject())
                {
                    foreach (var (field, change) in changes!.AsObject())
                    {
                        var kind = field == "watched" ? SyncKind.Watched : SyncKind.Ratings;
                        if (SyncCoreWorld.Text(change) != world.MdbList.Values.GetValueOrDefault((title, kind)))
                        {
                            world.MdbList.Change(title, kind, SyncCoreWorld.Text(change));
                        }
                    }
                }

                break;
            case "mdblist_empty":
                world.MdbList.Empty = (bool)value;
                break;
            case "refuse":
                world.Library.Refuse.Clear();
                world.Library.Refuse.UnionWith(value.AsArray().Select(item => item!.ToString()));
                break;
            case "now":
                world.Time = DateTime.Parse(value.ToString(), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal);
                break;
            case "days":
                world.Time = world.Time.AddDays((int)value);
                break;
            case "live":
                // Certain only that it was saved: what changed is seen from it
                await world.SavedAsync(value.ToString(), certain: false);
                break;
            case "unsent":
                await world.SavedAsync(value.ToString(), certain: false, send: false);
                break;
            case "sync":
                await world.RunAsync();
                break;
            case "expect":
                Expect(world, value, where);
                break;
            default:
                Assert.Fail($"{where}: unknown step {name}");
                break;
        }
    }

    private static void Expect(SyncCoreWorld world, JsonNode expected, string where)
    {
        if (expected["sent"] is { } sent)
        {
            Assert.Equal($"{where}: {string.Join(", ", sent.AsArray())}", $"{where}: {string.Join(", ", world.MdbList.Sent.Order(StringComparer.Ordinal))}");
        }

        world.MdbList.Sent.Clear();
        foreach (var (side, actual) in new (string, Func<string, SyncKind, string?>)[]
        {
            ("library", (item, kind) => world.Library.Items[item][kind]),
            ("mdblist", (title, kind) => world.MdbList.Values.GetValueOrDefault((title, kind))),
        })
        {
            foreach (var (name, state) in expected[side]?.AsObject() ?? [])
            {
                foreach (var (field, value) in state!.AsObject())
                {
                    var kind = field == "watched" ? SyncKind.Watched : SyncKind.Ratings;
                    Assert.Equal($"{where}: {side} {name} {field} {SyncCoreWorld.Text(value)}", $"{where}: {side} {name} {field} {actual(name, kind)}");
                }
            }
        }
    }
}
