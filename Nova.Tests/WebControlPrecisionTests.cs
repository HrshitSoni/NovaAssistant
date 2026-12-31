using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Nova.Core.Commands;
using Nova.Core.Computer;
using Nova.Server.AI;
using Nova.Server.AI.Agent;
using Nova.Server.AI.Agent.Engine;
using Nova.Server.Devices;
using Nova.Server.Diagnostics;
using Nova.Server.Execution.Memory;
using Nova.Server.Execution.Recipes;
using Nova.Server.Execution.Routing;
using Nova.Server.Execution.Runs;
using Nova.Server.Execution.Sessions;
using Nova.Server.Knowledge.Applications;
using Nova.Tests.Support;
using Xunit;
using static Nova.Tests.Support.Ui;

namespace Nova.Tests;

/// <summary>
/// Generic precision web-control tests covering five completely unrelated complex web workflows:
/// 1. Blank-tab fast web.navigate + creator channel tabs + timestamp card context.
/// 2. E-commerce &lt;select&gt; sort dropdown (computer.select_option -> web.select) + agent.read_page.
/// 3. Ranked list / forum row context associating #1's comments link + thread summary.
/// 4. Combined interactive+reading subgoal guard vs pure page-reading subgoals.
/// 5. Outdated browser extension version detection in DoctorService.
/// </summary>
public class WebControlPrecisionTests
{
    [Fact]
    public void WebDomAdapter_ParsesContextSelectOptionsTabsAndScrollMetadata()
    {
        const string json = """
        {
          "success": true,
          "url": "https://shop.example.org/search?q=usb+c+cable",
          "title": "usb c cable - Shop",
          "readyState": "complete",
          "mediaPlaying": false,
          "scrollY": 120,
          "maxScrollY": 2400,
          "elements": [
            { "id": 1, "tag": "select", "role": "", "type": "", "text": "Sort by", "value": "Featured", "href": "", "ctx": "", "options": ["Featured", "Price: Low to High", "Price: High to Low"], "focused": false, "selected": false, "inMain": true, "x": 900, "y": 80, "width": 160, "height": 32 },
            { "id": 2, "tag": "button", "role": "tab", "type": "", "text": "Latest", "value": "", "href": "", "ctx": "", "focused": false, "selected": true, "inMain": true, "x": 120, "y": 140, "width": 70, "height": 30 },
            { "id": 3, "tag": "a", "role": "link", "type": "", "text": "142 comments", "value": "", "href": "/item?id=101", "ctx": "1. Show HN: Local AI Agent | 312 points", "focused": false, "selected": false, "inMain": true, "x": 40, "y": 210, "width": 90, "height": 18 }
          ]
        }
        """;

        var app = new InstalledApplication { Name = "Brave Browser", BundleId = "com.brave.Browser" };
        Assert.True(WebDomAdapter.TryParseObservation(json, app, DateTime.UtcNow, out var obs));
        Assert.Equal(120, obs.ScrollY);
        Assert.Equal(2400, obs.MaxScrollY);

        var dropdown = obs.Elements.Single(e => e.SubRole == "dom:1");
        Assert.Equal("AXPopUpButton", dropdown.Role);
        Assert.Contains("Price: Low to High", dropdown.Context);
        Assert.True(dropdown.InMainContent);

        var tab = obs.Elements.Single(e => e.SubRole == "dom:2");
        Assert.Equal("AXTab", tab.Role);
        Assert.True(tab.Selected);

        var comments = obs.Elements.Single(e => e.SubRole == "dom:3");
        Assert.Equal("AXLink", comments.Role);
        Assert.Contains("1. Show HN: Local AI Agent", comments.Context);

        // Verify select_option translates to web.select with id, option, label.
        var selectAction = new NovaAgentAction
        {
            Type = "computer.select_option",
            Arguments = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase)
            {
                ["option"] = JsonSerializer.SerializeToElement("Price: Low to High")
            }
        };
        Assert.True(WebDomAdapter.TryBuildWebCommand(selectAction, dropdown, "sort by price low to high", out var cmd));
        Assert.Equal("web.select", cmd.Type);
        Assert.Equal("1", cmd.Arguments["id"]);
        Assert.Equal("Price: Low to High", cmd.Arguments["option"]);
    }

    [Fact]
    public void ObservationProjector_PreservesWebTabsSortDropdownsAndCardContext_EvenOnCrowdedPages()
    {
        var elements = new List<AccessibilityElement>
        {
            new() { Role = "AXWindow", Title = "Creator Channel - VideoSite", Value = "https://video.example.org/@creator" },
            new() { Role = "AXTextField", SubRole = "dom:url", Title = "Address and search bar", Value = "https://video.example.org/@creator" },
            new() { Role = "AXTab", SubRole = "dom:1", Title = "Videos", Actions = new() { "AXPress" }, InMainContent = true },
            new() { Role = "AXTab", SubRole = "dom:2", Title = "Latest", Actions = new() { "AXPress" }, InMainContent = true },
            new() { Role = "AXPopUpButton", SubRole = "dom:3", Title = "Sort by", Context = "options: Featured | Price: Low to High", Actions = new() { "AXPress" }, InMainContent = true }
        };

        // Flood the observation with 50 sidebar links that all match the keyword "chess".
        for (var i = 0; i < 50; i++)
        {
            elements.Add(new AccessibilityElement
            {
                Role = "AXLink",
                SubRole = $"dom:{10 + i}",
                Title = $"Chess recommendation #{i}",
                Description = $"/watch?v=rec{i}",
                Context = "2 years ago",
                Actions = new() { "AXPress" },
                InMainContent = false
            });
        }

        // One main-content latest video with timestamp context.
        elements.Add(new AccessibilityElement
        {
            Role = "AXLink",
            SubRole = "dom:99",
            Title = "New Chess Game Breakdown",
            Description = "/watch?v=latest1",
            Context = "2 hours ago · 120K views",
            Actions = new() { "AXPress" },
            InMainContent = true
        });

        var obs = ObservationIndex.Create(new AccessibilityObservation
        {
            Application = "Brave Browser",
            ScrollY = 0,
            MaxScrollY = 1800,
            Elements = elements
        }, 1, 120);

        var view = ObservationProjector.Project(new ProjectionRequest
        {
            Observation = obs,
            RelevanceTexts = new[] { "play latest video by creator chess" },
            InputValues = new[] { "creator" },
            CharBudget = 9000,
            MaxElements = 25
        });

        // Structural web controls (tabs + sort dropdown) AND main content with ctx must survive crowding.
        Assert.Contains(view.Elements, e => Equals(e.GetValueOrDefault("title"), "Videos"));
        Assert.Contains(view.Elements, e => Equals(e.GetValueOrDefault("title"), "Latest"));
        Assert.Contains(view.Elements, e => Equals(e.GetValueOrDefault("title"), "Sort by") &&
                                            (e.GetValueOrDefault("ctx")?.ToString() ?? "").Contains("Price: Low to High"));
        Assert.Contains(view.Elements, e => Equals(e.GetValueOrDefault("title"), "New Chess Game Breakdown") &&
                                            (e.GetValueOrDefault("ctx")?.ToString() ?? "").Contains("2 hours ago"));
    }

    [Fact]
    public async Task NovaAgent_EcommerceSortSelectOption_AndPlannerReadPage_WorkEndToEnd()
    {
        var h = new Harness("Brave Browser");
        h.Device.Add("Brave Browser", Window("New Tab - Brave Browser"));

        var currentUrl = "brave://newtab";
        var currentTitle = "New Tab";
        var sortedLowToHigh = false;

        h.Device.Intercept = (_, type, args) =>
        {
            if (type == "web.status")
            {
                return new NovaCommandResult
                {
                    Success = true,
                    Message = JsonSerializer.Serialize(new
                    {
                        success = true,
                        available = true,
                        transport = "extension",
                        extVersion = 2,
                        tabs = new[] { new { id = 1, title = currentTitle, url = currentUrl, active = true } }
                    })
                };
            }
            if (type == "web.navigate")
            {
                currentUrl = args["url"];
                currentTitle = "Shop Home";
                return new NovaCommandResult { Success = true, Message = JsonSerializer.Serialize(new { success = true, navigated = currentUrl, tabId = 1 }) };
            }
            if (type == "web.inspect")
            {
                // Simulate brave://newtab rejecting script injection initially!
                if (currentUrl.StartsWith("brave://", StringComparison.OrdinalIgnoreCase))
                    return new NovaCommandResult { Success = false, Message = "{\"success\":false,\"error\":\"Cannot access a chrome:// URL\"}" };

                var sortVal = sortedLowToHigh ? "Price: Low to High" : "Featured";
                var firstItem = sortedLowToHigh ? "Basic USB-C Cable" : "Premium Dock";
                var firstCtx = sortedLowToHigh ? "$4.99 · 4.6 stars" : "$89.99 · 4.8 stars";
                return new NovaCommandResult
                {
                    Success = true,
                    Message = JsonSerializer.Serialize(new
                    {
                        success = true,
                        url = currentUrl,
                        title = currentTitle,
                        readyState = "complete",
                        mediaPlaying = false,
                        scrollY = 0,
                        maxScrollY = 1200,
                        elements = new object[]
                        {
                            new { id = 1, tag = "select", role = "", type = "", text = "Sort by", value = sortVal, href = "", ctx = "", options = new[] { "Featured", "Price: Low to High", "Price: High to Low" }, focused = false, selected = false, inMain = true, x = 800, y = 80, width = 150, height = 30 },
                            new { id = 2, tag = "a", role = "link", type = "", text = firstItem, value = "", href = "/product/1", ctx = firstCtx, focused = false, selected = false, inMain = true, x = 100, y = 200, width = 200, height = 24 }
                        }
                    })
                };
            }
            if (type == "web.select")
            {
                Assert.Equal("Price: Low to High", args["option"]);
                sortedLowToHigh = true;
                currentUrl = "https://shop.example.org/?sort=price-asc";
                return new NovaCommandResult { Success = true, Message = "{\"success\":true,\"selected\":\"Price: Low to High\",\"value\":\"price-asc\"}" };
            }
            if (type == "web.read")
            {
                return new NovaCommandResult
                {
                    Success = true,
                    Message = "{\"success\":true,\"title\":\"Shop Home\",\"url\":\"https://shop.example.org/?sort=price-asc\",\"text\":\"1. Basic USB-C Cable - $4.99 (4.6 stars)\\n2. Braided Cable - $7.50\"}"
                };
            }
            return null;
        };

        h.Ai.IntentResponses.Enqueue(IntentJson.Steps(
            "open shop.example.org, sort by price low to high, and tell me the cheapest item",
            ("open shop.example.org", "Brave Browser", null),
            ("sort by price low to high and tell me the cheapest item", "Brave Browser", null)));

        // Planner call 1: select "Price: Low to High" in dropdown (ref 2 = Sort by).
        // Planner call 2: call agent.read_page to extract cheapest item from sorted page.
        h.Ai.Say(
            c =>
            {
                // Verify top-level page metadata and dropdown options ctx were exposed to the planner!
                Assert.Equal("https://shop.example.org", c.Root.GetProperty("page").GetProperty("url").GetString());
                return $"{{\"type\":\"computer.select_option\",\"arguments\":{{\"ref\":{c.IdOf("Sort by")},\"option\":\"Price: Low to High\"}},\"message\":\"sort low to high\"}}";
            },
            _ => "{\"type\":\"agent.read_page\",\"arguments\":{\"question\":\"What is the cheapest item and its price?\"},\"message\":\"read cheapest product\"}");

        h.Ai.PageReaderResponses.Enqueue("{\"answered\":true,\"answer\":\"Basic USB-C Cable at $4.99\"}");

        var res = await h.RunAsync("open shop.example.org, sort by price low to high, and tell me the cheapest item");

        Assert.True(res.Success, res.Message);
        Assert.True(sortedLowToHigh);
        // Fast web.navigate worked even starting from brave://newtab (zero slow AX typing)!
        Assert.Contains(h.Device.Log, c => c.Type == "web.navigate" && c.Args["url"] == "https://shop.example.org");
        Assert.Contains(h.Device.Log, c => c.Type == "web.select" && c.Args["option"] == "Price: Low to High");
        Assert.Contains(h.Device.Log, c => c.Type == "web.read");
        Assert.Contains("Basic USB-C Cable at $4.99", res.Message);
    }

    [Fact]
    public void IsPageContentReadingSubgoal_DistinguishesInteractivePlusReadFromPureRead()
    {
        Assert.False(NovaAgent.IsPageContentReadingSubgoal("sort by price low to high and tell me the cheapest one"));
        Assert.False(NovaAgent.IsPageContentReadingSubgoal("filter by Science Fiction and list the top books"));
        Assert.False(NovaAgent.IsPageContentReadingSubgoal("open problem 4A and tell me its time limit"));
        Assert.False(NovaAgent.IsPageContentReadingSubgoal("click the comments link and summarize the discussion"));

        Assert.True(NovaAgent.IsPageContentReadingSubgoal("tell me how many stars and open issues it has"));
        Assert.True(NovaAgent.IsPageContentReadingSubgoal("tell the title and price of the cheapest book shown"));
        Assert.True(NovaAgent.IsPageContentReadingSubgoal("find the cheapest book shown"));
        Assert.True(NovaAgent.IsPageContentReadingSubgoal("summarize the main opinions in the discussion"));
        Assert.True(NovaAgent.IsPageContentReadingSubgoal("extract its time limit and memory limit"));
        Assert.False(NovaAgent.IsPageContentReadingSubgoal("tell Bob hello on WhatsApp"));
    }

    [Fact]
    public async Task DoctorService_WarnsWhenBrowserExtensionProtocolVersionIsOutdated()
    {
        var registry = new DeviceRegistry();
        registry.Register(new DeviceInfo { DeviceId = "Mac", Name = "Mac", Type = "Mac" }, "conn-1");

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Model:BaseUrl"] = "https://api.groq.com/openai/v1",
                ["Model:Model"] = "openai/gpt-oss-120b",
                ["Model:ApiKey"] = "gsk_test"
            })
            .Build();

        var oldExtDevice = new FakeDevice();
        oldExtDevice.Intercept = (_, type, _) => type switch
        {
            "web.status" => new NovaCommandResult { Success = true, Message = "{\"success\":true,\"available\":true,\"transport\":\"extension\",\"tabCount\":3}" },
            "computer.bluetooth" => new NovaCommandResult { Success = true, Message = "{\"success\":true,\"state\":\"on\"}" },
            _ => null
        };

        var doctor1 = new DoctorService(config, registry, oldExtDevice, new EmptyRecipeStore(), new AlwaysAllowPermissions());
        var json1 = JsonSerializer.Serialize(await doctor1.CheckAsync(new[] { "http://localhost:5059" }));
        Assert.Contains("OUTDATED v1", json1);
        Assert.Contains("Reload", json1);

        var freshExtDevice = new FakeDevice();
        freshExtDevice.Intercept = (_, type, _) => type switch
        {
            "web.status" => new NovaCommandResult { Success = true, Message = "{\"success\":true,\"available\":true,\"transport\":\"extension\",\"extVersion\":2,\"tabCount\":3}" },
            "computer.bluetooth" => new NovaCommandResult { Success = true, Message = "{\"success\":true,\"state\":\"on\"}" },
            _ => null
        };

        var doctor2 = new DoctorService(config, registry, freshExtDevice, new EmptyRecipeStore(), new AlwaysAllowPermissions());
        var json2 = JsonSerializer.Serialize(await doctor2.CheckAsync(new[] { "http://localhost:5059" }));
        Assert.Contains("Browser extension DOM v2 is active", json2);
        Assert.DoesNotContain("OUTDATED", json2);
    }

    [Fact]
    public void ObservationProjector_OmitsBoundsOnWebDomElements_AndBoostsEarlyRankedItems()
    {
        var elements = new List<AccessibilityElement>
        {
            new() { Role = "AXWindow", Title = "Forum Front Page - Brave Browser", Value = "https://forum.example.org/" },
            new() { Role = "AXTextField", SubRole = "dom:url", Title = "Address and search bar", Value = "https://forum.example.org/" },
            new() { Role = "AXLink", SubRole = "dom:1", Title = "comments", Description = "/newcomments", Actions = new() { "AXPress" }, X = 20, Y = 10, Width = 60, Height = 16 },
            new() { Role = "AXLink", SubRole = "dom:2", Title = "Top Story Headline", Description = "https://ext.example.org/", Context = "1. (ext.example.org)", Actions = new() { "AXPress" }, X = 20, Y = 40, Width = 200, Height = 18 },
            new() { Role = "AXLink", SubRole = "dom:3", Title = "3 hours ago · 42 comments", Description = "/item?id=1001", Context = "1. Top Story Headline | 200 points", Actions = new() { "AXPress" }, X = 20, Y = 58, Width = 120, Height = 14 }
        };

        for (var i = 2; i <= 40; i++)
        {
            elements.Add(new AccessibilityElement
            {
                Role = "AXLink",
                SubRole = $"dom:{i * 2}",
                Title = $"Story #{i}",
                Description = $"https://s{i}.example.org/",
                Context = $"{i}. (s{i}.example.org)",
                Actions = new() { "AXPress" },
                X = 20,
                Y = 50 + i * 30,
                Width = 180,
                Height = 16
            });
            elements.Add(new AccessibilityElement
            {
                Role = "AXLink",
                SubRole = $"dom:{i * 2 + 1}",
                Title = $"{i} hours ago · {10 + i} comments",
                Description = $"/item?id={1000 + i}",
                Context = $"{i}. Story #{i} | 50 points",
                Actions = new() { "AXPress" },
                X = 20,
                Y = 66 + i * 30,
                Width = 120,
                Height = 14
            });
        }

        var obs = ObservationIndex.Create(new AccessibilityObservation { Application = "Brave Browser", Elements = elements }, 1, 120);
        var view = ObservationProjector.Project(new ProjectionRequest
        {
            Observation = obs,
            RelevanceTexts = new[] { "open the comments of the top story" },
            CharBudget = 7500,
            MaxElements = 38
        });

        var topComments = view.Elements.FirstOrDefault(e => (e.GetValueOrDefault("title")?.ToString() ?? "").Contains("42 comments"));
        Assert.NotNull(topComments);
        Assert.False(topComments!.ContainsKey("bounds"));
        Assert.True(view.Elements.Count >= 32, $"Expected compact web projection to fit >=32 elements, got {view.Elements.Count}.");

        // Native AX elements (non-dom:) must still keep bounds.
        var nativeObs = ObservationIndex.Create(new AccessibilityObservation
        {
            Application = "Calculator",
            Elements = new List<AccessibilityElement>
            {
                new() { Role = "AXWindow", Title = "Calculator" },
                new() { Role = "AXButton", Title = "7", Actions = new() { "AXPress" }, X = 10, Y = 20, Width = 40, Height = 40 }
            }
        }, 1, 50);
        var nativeView = ObservationProjector.Project(new ProjectionRequest
        {
            Observation = nativeObs,
            RelevanceTexts = new[] { "press 7" },
            CharBudget = 4000
        });
        var nativeBtn = nativeView.Elements.Single(e => Equals(e.GetValueOrDefault("title"), "7"));
        Assert.True(nativeBtn.ContainsKey("bounds"));
    }

    [Fact]
    public async Task NovaAgent_DropsStrayEnterAfterWebNavigateBatch()
    {
        var h = new Harness("Brave Browser");
        h.Device.Add("Brave Browser", Window("Home - Brave Browser"));

        var url = "https://site.example.org/";
        var title = "Home";

        h.Device.Intercept = (_, type, args) =>
        {
            if (type == "web.status")
                return new NovaCommandResult { Success = true, Message = "{\"success\":true,\"available\":true,\"transport\":\"extension\",\"extVersion\":2,\"tabs\":[]}" };
            if (type == "web.navigate")
            {
                url = args["url"];
                title = "Target Section";
                return new NovaCommandResult { Success = true, Message = JsonSerializer.Serialize(new { success = true, navigated = url, url, title, tabId = 1 }) };
            }
            if (type == "web.inspect")
            {
                return new NovaCommandResult
                {
                    Success = true,
                    Message = JsonSerializer.Serialize(new
                    {
                        success = true,
                        url,
                        title,
                        readyState = "complete",
                        mediaPlaying = false,
                        elements = new[] { new { id = 1, tag = "a", role = "link", type = "", text = "Section", value = "", href = "/section", ctx = "", focused = false, selected = false, inMain = true, x = 10, y = 10, width = 80, height = 20 } }
                    })
                };
            }
            return null;
        };

        h.Ai.IntentResponses.Enqueue(IntentJson.Steps(
            "open site.example.org and go to the section page",
            ("open site.example.org", "Brave Browser", null),
            ("navigate to the section page", "Brave Browser", null)));

        // Planner returns a 2-step batch [set address bar -> press enter]; web.navigate handles step 1,
        // so step 2 (computer.press_key enter) MUST be dropped instead of sent into the new page.
        h.Ai.Say(
            c => $"{{\"actions\":[{{\"type\":\"computer.set_accessibility_value\",\"arguments\":{{\"ref\":{c.IdOf("Address and search bar")},\"value\":\"https://site.example.org/section\"}}}},{{\"type\":\"computer.press_key\",\"arguments\":{{\"key\":\"enter\"}}}}],\"message\":\"navigate to section\"}}",
            _ => "{\"type\":\"agent.subtask_done\",\"arguments\":{\"evidence\":[0],\"message\":\"section page loaded\"},\"message\":\"done\"}");

        var res = await h.RunAsync("open site.example.org and go to the section page");

        Assert.True(res.Success, res.Message);
        Assert.Contains(h.Device.Log, c => c.Type == "web.navigate" && c.Args["url"] == "https://site.example.org/section");
        Assert.DoesNotContain(h.Device.Log, c => c.Type == "computer.press_key");
    }

    [Fact]
    public void NavigationAndInAppContinuation_CoverHomepageAndInBrowserClicks_WithoutHijackingOsRecipes()
    {
        Assert.True(NavigationEvidence.IsPageOpenGoal("open Codeforces homepage"));
        Assert.True(NavigationEvidence.IsPageOpenGoal("go to the home page"));
        Assert.False(NavigationEvidence.IsPageOpenGoal("open the settings page"));

        var state = new AgentExecutionState { WebDomAvailable = true };
        SubgoalState Sub(int idx, string goal) => new() { Index = idx, Goal = goal };

        Assert.True(NovaAgent.IsInAppContinuationSubgoal(state, Sub(1, "navigate to the Problemset page")));
        Assert.True(NovaAgent.IsInAppContinuationSubgoal(state, Sub(1, "go to the Videos section")));
        Assert.True(NovaAgent.IsInAppContinuationSubgoal(state, Sub(1, "open the comments of the top story")));
        Assert.True(NovaAgent.IsInAppContinuationSubgoal(state, Sub(2, "Open the dotnet/runtime repository")));
        Assert.True(NovaAgent.IsInAppContinuationSubgoal(state, Sub(2, "open problem 4A Watermelon")));

        // Separate desktop/OS capabilities must remain eligible for recipe routing.
        Assert.False(NovaAgent.IsInAppContinuationSubgoal(state, Sub(1, "turn on bluetooth")));
        Assert.False(NovaAgent.IsInAppContinuationSubgoal(state, Sub(1, "set the volume to 25 percent")));
        Assert.False(NovaAgent.IsInAppContinuationSubgoal(state, Sub(1, "take a screenshot")));
        Assert.False(NovaAgent.IsInAppContinuationSubgoal(state, Sub(1, "open Notes")));
    }

    [Fact]
    public async Task NovaAgent_MediaClick_WaitsBrieflyForVideoBufferBeforeReplanning()
    {
        var h = new Harness("Brave Browser");
        h.Device.Add("Brave Browser", Window("Creator Videos - Brave Browser"));

        var clickedVideo = false;
        var postClickInspects = 0;

        h.Device.Intercept = (_, type, _) =>
        {
            if (type == "web.click")
            {
                clickedVideo = true;
                return new NovaCommandResult { Success = true, Message = "{\"success\":true,\"clicked\":\"Latest Chess Video\",\"href\":\"/watch?v=xyz\",\"url\":\"https://video.example.org/watch?v=xyz\",\"title\":\"Latest Chess Video\"}" };
            }
            if (type == "web.inspect")
            {
                if (!clickedVideo)
                {
                    return new NovaCommandResult
                    {
                        Success = true,
                        Message = JsonSerializer.Serialize(new
                        {
                            success = true,
                            url = "https://video.example.org/@creator/videos",
                            title = "Creator Videos",
                            readyState = "complete",
                            mediaPlaying = false,
                            elements = new object[]
                            {
                                new { id = 1, tag = "a", role = "link", type = "", text = "Latest Chess Video", value = "", href = "/watch?v=xyz", ctx = "1 hour ago", focused = false, selected = false, inMain = true, x = 20, y = 100, width = 200, height = 24 },
                                new { id = 2, tag = "a", role = "link", type = "", text = "Older Chess Video", value = "", href = "/watch?v=old", ctx = "2 days ago", focused = false, selected = false, inMain = true, x = 20, y = 150, width = 200, height = 24 }
                            }
                        })
                    };
                }

                postClickInspects++;
                // First 2 post-click inspections: watch page loaded with <video>, still buffering (mediaPlaying=false).
                // 3rd post-click inspection: video starts playing (mediaPlaying=true)!
                var playing = postClickInspects >= 3;
                return new NovaCommandResult
                {
                    Success = true,
                    Message = JsonSerializer.Serialize(new
                    {
                        success = true,
                        url = "https://video.example.org/watch?v=xyz",
                        title = "Latest Chess Video",
                        readyState = "complete",
                        mediaPlaying = playing,
                        elements = new object[]
                        {
                            new { id = 1, tag = "video", role = "", type = "", text = "", value = "", href = "", ctx = "", focused = false, selected = false, inMain = true, x = 0, y = 60, width = 800, height = 450 },
                            new { id = 2, tag = "a", role = "link", type = "", text = "Recommended Chess Battle", value = "", href = "/watch?v=rec", ctx = "1 year ago", focused = false, selected = false, inMain = false, x = 820, y = 100, width = 200, height = 24 }
                        }
                    })
                };
            }
            return null;
        };

        h.Ai.IntentResponses.Enqueue(IntentJson.Single("Brave Browser", "play latest chess video", "play_video"));
        // Only ONE planner reply supplied: if Nova failed to wait for buffering, it would ask the planner a 2nd time!
        h.Ai.Say(c => $"{{\"type\":\"computer.find_and_press\",\"arguments\":{{\"ref\":{c.IdOf("Latest Chess Video")}}},\"message\":\"play latest video\"}}");

        var res = await h.RunAsync("play latest chess video");

        Assert.True(res.Success, res.Message);
        Assert.Equal(1, h.Device.Log.Count(c => c.Type == "web.click"));
        Assert.Contains("Latest Chess Video", res.Subgoals[0].Evidence);
    }

    [Fact]
    public void TryNormalizeHttpUrl_RejectsDottedCodeIdentifiers_WhileAcceptingRealDomains()
    {
        Assert.False(NovaAgent.TryNormalizeHttpUrl("collections.Counter", out _));
        Assert.False(NovaAgent.TryNormalizeHttpUrl("collections.counter", out _));
        Assert.False(NovaAgent.TryNormalizeHttpUrl("Array.prototype.map", out _));
        Assert.False(WebDomAdapter.LooksLikeNavigableUrl("Array.prototype.map"));
        Assert.True(WebDomAdapter.LooksLikeNavigableUrl("developer.mozilla.org"));
        Assert.True(WebDomAdapter.LooksLikeNavigableUrl("localhost:5059"));
        Assert.False(NovaAgent.TryNormalizeHttpUrl("System.String", out _));
        Assert.False(NovaAgent.TryNormalizeHttpUrl("os.path", out _));
        Assert.False(NovaAgent.TryNormalizeHttpUrl("readme.md", out _));
        Assert.False(NovaAgent.TryNormalizeHttpUrl("script.py", out _));

        Assert.True(NovaAgent.TryNormalizeHttpUrl("docs.python.org", out var u1));
        Assert.Equal("https://docs.python.org", u1);
        Assert.True(NovaAgent.TryNormalizeHttpUrl("quotes.toscrape.com", out var u2));
        Assert.Equal("https://quotes.toscrape.com", u2);
        Assert.True(NovaAgent.TryNormalizeHttpUrl("en.wikipedia.org", out var u3));
        Assert.Equal("https://en.wikipedia.org", u3);
        Assert.True(NovaAgent.TryNormalizeHttpUrl("https://custom.internal/docs", out var u4));
        Assert.Equal("https://custom.internal/docs", u4);
        Assert.True(NovaAgent.TryNormalizeHttpUrl("http://localhost:5059", out var u5));
        Assert.Equal("http://localhost:5059", u5);
    }

    [Fact]
    public void MemoryHelpersAndRequestSplitter_HandleCompoundRememberCommandsCleanly()
    {
        Assert.True(MemoryHelpers.TryParseRemember("remember that my test server port is 5059", out var k, out var v));
        Assert.Equal("test server port", k);
        Assert.Equal("5059", v);

        const string compound = "remember that my test server port is 5059, calculate (245 * 18) - 410, and copy the text Nova check complete to my clipboard";
        Assert.False(MemoryHelpers.TryParseRemember(compound, out _, out _));

        var clauses = RequestSplitter.Split(compound);
        Assert.Equal(new[]
        {
            "remember that my test server port is 5059",
            "calculate (245 * 18) - 410",
            "copy the text Nova check complete to my clipboard"
        }, clauses.ToArray());
    }

    [Fact]
    public async Task SubgoalAnswerRecipe_SurfacesAnswerInFinalResponse()
    {
        var h = new Harness("Brave Browser");
        h.Device.Add("Brave Browser", Window("Docs - Brave Browser"));
        h.SubgoalCapabilities = new FixedSubgoalCapability(goal =>
            goal.Contains("example", StringComparison.OrdinalIgnoreCase)
                ? new CapabilityOutcome
                {
                    Matched = true,
                    Ok = true,
                    Verified = true,
                    Status = "Completed",
                    RecipeId = "reason.solve",
                    Message = "from collections import Counter\nprint(Counter(['a', 'b', 'a']))"
                }
                : CapabilityOutcome.NoMatch(new RouteDecision { Goal = goal }));

        h.Ai.IntentResponses.Enqueue(IntentJson.Single("Brave Browser", "provide a short example of Counter", "answer"));
        var res = await h.RunAsync("provide a short example of Counter");

        Assert.True(res.Success, res.Message);
        Assert.Contains("from collections import Counter", res.Message);
    }

    [Fact]
    public async Task CompoundPlanner_ExecutesRememberAndMathInSequence()
    {
        var mem = new InMemoryStore();
        var mathRecipe = new RecipeDefinition
        {
            Id = "math.calculate",
            Title = "Calculate a math expression",
            Risk = RiskLevels.Reversible,
            Params = { new RecipeParam { Name = "expression", Required = true } },
            Steps = { new RecipeStep { Id = "eval", Mechanism = "math", Op = "evaluate", Output = "result", Args = { ["expression"] = "{{expression}}" } } },
            Post = { new RecipeCheck { Check = "not_empty", Args = { ["text"] = "{{result}}" } } }
        };
        var store = new StaticRecipeStore(mathRecipe);
        var mechanisms = new MechanismRegistry(new IMechanism[] { new MathMechanism() });
        var router = new CapabilityRouter(new DummyModel());
        var runner = new RecipeRunner(mechanisms, new AlwaysPassChecks(), (id, _) => store.GetAsync(id), new AlwaysAllowPermissions());
        var service = new CapabilityService(store, router, runner, new EmptyTraceStore());
        var planner = new CompoundPlanner(service, mem);

        var outcome = await planner.TryAsync(
            new NovaAgentRequest { Goal = "remember that my test server port is 5059, and calculate (245 * 18) - 410" },
            CancellationToken.None);

        Assert.True(outcome.Handled);
        Assert.True(outcome.Ok, outcome.Message);
        Assert.True(outcome.Verified);
        Assert.Contains("4000", outcome.Message);
        Assert.Contains("Remembered 'test server port' = '5059'", outcome.Message);
        var saved = await mem.ListAsync();
        Assert.Single(saved);
        Assert.Equal("5059", saved[0].Value);
    }

    [Fact]
    public void AgentRequestHandler_DoesNotFallbackToAgent_WhenWebBackHasNoHistory()
    {
        var backRecipe = new RecipeDefinition { Id = "web.back", Title = "Go back", Risk = RiskLevels.Reversible };
        var noHistory = new CapabilityOutcome
        {
            Matched = true,
            Ok = false,
            Status = "Failed",
            RecipeId = "web.back",
            Message = "Cannot go back: Cannot find a next page in history.",
            Decision = new RouteDecision { Goal = "go back", Recipe = backRecipe }
        };
        Assert.False(AgentRequestHandler.IsSafeRecipeFallback(noHistory));

        var appRecipe = new RecipeDefinition { Id = "app.open", Title = "Open an app", Risk = RiskLevels.Reversible };
        var missingApp = new CapabilityOutcome
        {
            Matched = true,
            Ok = false,
            Status = "Failed",
            RecipeId = "app.open",
            Message = "Unable to find application named 'ExampleSite'.",
            Decision = new RouteDecision { Goal = "open ExampleSite", Recipe = appRecipe }
        };
        Assert.True(AgentRequestHandler.IsSafeRecipeFallback(missingApp));
    }

    [Fact]
    public void ObservationProjector_RevealsMenuBarAutomatically_WhenNativeAppHasZeroWindows()
    {
        var zeroWindowObs = ObservationIndex.Create(new AccessibilityObservation
        {
            Application = "TextEdit",
            Elements = new List<AccessibilityElement>
            {
                new() { Role = "AXApplication", Title = "TextEdit", Depth = 0 },
                new() { Role = "AXMenuBar", Depth = 1 },
                new() { Role = "AXMenuBarItem", Title = "File", Actions = new() { "AXPress" }, Depth = 2 },
                new() { Role = "AXMenuItem", Title = "New", Actions = new() { "AXPress" }, Depth = 3 }
            }
        }, 1, 100);

        var zeroWinView = ObservationProjector.Project(new ProjectionRequest
        {
            Observation = zeroWindowObs,
            RelevanceTexts = new[] { "type Nova native app check" },
            CharBudget = 4000
        });
        Assert.Contains(zeroWinView.Elements, e => Equals(e.GetValueOrDefault("title"), "File"));
        Assert.Contains(zeroWinView.Elements, e => Equals(e.GetValueOrDefault("title"), "New"));

        // When a normal window control exists, menus stay hidden unless requested.
        var normalObs = ObservationIndex.Create(new AccessibilityObservation
        {
            Application = "TextEdit",
            Elements = new List<AccessibilityElement>
            {
                new() { Role = "AXApplication", Title = "TextEdit", Depth = 0 },
                new() { Role = "AXMenuBar", Depth = 1 },
                new() { Role = "AXMenuBarItem", Title = "File", Actions = new() { "AXPress" }, Depth = 2 },
                new() { Role = "AXWindow", Title = "Untitled", Depth = 1 },
                new() { Role = "AXTextArea", Title = "Document", Actions = new() { "AXPress" }, Depth = 2 }
            }
        }, 1, 100);

        var normalView = ObservationProjector.Project(new ProjectionRequest
        {
            Observation = normalObs,
            RelevanceTexts = new[] { "type Nova native app check" },
            CharBudget = 4000
        });
        Assert.DoesNotContain(normalView.Elements, e => Equals(e.GetValueOrDefault("title"), "File"));
    }

    [Fact]
    public void SubgoalVerifier_AcceptsInputFoundInElementContext()
    {
        var baseline = ObservationIndex.Create(new AccessibilityObservation
        {
            Application = "Brave Browser",
            Elements = new List<AccessibilityElement>
            {
                new() { Role = "AXWindow", Title = "Form - Brave Browser", Value = "https://example.org/form" },
                new() { Role = "AXCheckBox", SubRole = "dom:1", Title = "bacon", Context = "Pizza Toppings: Bacon", Selected = false, Actions = new() { "AXPress" } }
            }
        }, 1, 50);

        var fresh = ObservationIndex.Create(new AccessibilityObservation
        {
            Application = "Brave Browser",
            Elements = new List<AccessibilityElement>
            {
                new() { Role = "AXWindow", Title = "Form - Brave Browser", Value = "https://example.org/form" },
                new() { Role = "AXCheckBox", SubRole = "dom:1", Title = "bacon", Context = "Pizza Toppings: Bacon", Selected = true, Actions = new() { "AXPress" } }
            }
        }, 2, 50);

        var sub = new SubgoalState { Index = 0, Goal = "select Bacon topping", Baseline = baseline };
        var state = new AgentExecutionState();
        state.Ledger.Add(new ActionRecord
        {
            Step = 1,
            SubgoalIndex = 0,
            Type = "computer.find_and_press",
            Outcome = ActionOutcome.Succeeded,
            GenerationBefore = 1,
            GenerationAfter = 2
        });

        var claim = new EvidenceClaim { EvidenceIdentities = new[] { fresh.Identity[1] } };
        var verdict = SubgoalVerifier.Verify(state, sub, fresh, claim, new[] { "Pizza Toppings", "Bacon" });

        Assert.True(verdict.Verified, verdict.Reason);
    }

    [Fact]
    public void WebDomAdapter_HandlesNegativeNumericScrollAndSortableTableHeaders()
    {
        var scrollUp = new NovaAgentAction
        {
            Type = "computer.scroll",
            Arguments = new Dictionary<string, JsonElement>
            {
                ["amount"] = JsonSerializer.SerializeToElement(-10)
            }
        };
        Assert.True(WebDomAdapter.TryBuildWebCommand(scrollUp, null, "scroll up", out var upCmd));
        Assert.Equal("web.scroll", upCmd.Type);
        Assert.Equal("up", upCmd.Arguments["direction"]);
        Assert.Equal("600", upCmd.Arguments["amount"]);

        var scrollDown = new NovaAgentAction
        {
            Type = "computer.scroll",
            Arguments = new Dictionary<string, JsonElement>
            {
                ["amount"] = JsonSerializer.SerializeToElement(5)
            }
        };
        Assert.True(WebDomAdapter.TryBuildWebCommand(scrollDown, null, "scroll down", out var downCmd));
        Assert.Equal("down", downCmd.Arguments["direction"]);
        Assert.Equal("300", downCmd.Arguments["amount"]);

        const string tableJson = """
        {
          "success": true,
          "url": "https://example.org/tables",
          "title": "Tables",
          "elements": [
            { "id": 1, "tag": "th", "role": "", "type": "", "text": "Due", "value": "", "href": "", "ctx": "", "focused": false, "selected": false, "inMain": true, "x": 200, "y": 100, "width": 80, "height": 24 }
          ]
        }
        """;
        var app = new InstalledApplication { Name = "Brave Browser", BundleId = "com.brave.Browser" };
        Assert.True(WebDomAdapter.TryParseObservation(tableJson, app, DateTime.UtcNow, out var obs));
        var header = obs.Elements.Single(e => e.SubRole == "dom:1");
        Assert.Equal("AXButton", header.Role);
        Assert.Equal("Due", header.Title);
    }

    [Fact]
    public void ConversationNormalizer_TriggersAndGroundsFollowUpFromPreviousResult()
    {
        Assert.True(ConversationNormalizer.NeedsNormalization("now double the larger root", hasHistory: true));
        Assert.False(ConversationNormalizer.NeedsNormalization("now double the larger root", hasHistory: false));

        var history = new[]
        {
            new SessionTurn
            {
                Goal = "solve x^2 - 7x + 12 = 0",
                Status = "Completed",
                Summary = "Done: Factor the quadratic... Answer: x = 3 or x = 4"
            }
        };

        Assert.True(ConversationNormalizer.IsGrounded(
            "calculate 2 * 4",
            "now double the larger root",
            history,
            Array.Empty<MemoryEntry>()));
        Assert.False(ConversationNormalizer.IsGrounded(
            "calculate 2 * 999",
            "now double the larger root",
            history,
            Array.Empty<MemoryEntry>()));
    }

    [Fact]
    public void RequestSplitterAndInAppContinuation_RouteWorkspaceOpenAppsCleanly()
    {
        var split = RequestSplitter.Split("open Finder, take a screenshot, and tell me what apps I currently have open");
        Assert.Equal(new[]
        {
            "open Finder",
            "take a screenshot",
            "tell me what apps I currently have open"
        }, split.ToArray());

        // Dependent page-reading clauses after opening a website must NOT be split out of the browser flow.
        var webStay = RequestSplitter.Split("open wikipedia.org, search for Alan Turing, and tell me his birth date");
        Assert.Single(webStay);

        var state = new AgentExecutionState();
        Assert.False(NovaAgent.IsInAppContinuationSubgoal(state, new SubgoalState { Index = 2, Goal = "list currently open apps" }));
        Assert.False(NovaAgent.IsInAppContinuationSubgoal(state, new SubgoalState { Index = 2, Goal = "tell me what apps I currently have open" }));
    }

    private sealed class FixedSubgoalCapability : ISubgoalCapabilityRunner
    {
        private readonly Func<string, CapabilityOutcome> _fn;
        public FixedSubgoalCapability(Func<string, CapabilityOutcome> fn) => _fn = fn;
        public Task<CapabilityOutcome> RunAsync(string goal, string deviceId, bool confirm, CancellationToken ct) =>
            Task.FromResult(_fn(goal));
    }

    private sealed class InMemoryStore : IMemoryStore
    {
        private readonly List<MemoryEntry> _entries = new();
        public Task<IReadOnlyList<MemoryEntry>> ListAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<MemoryEntry>>(_entries.ToList());
        public Task SetAsync(string key, string value, string category = "fact", CancellationToken ct = default)
        {
            _entries.RemoveAll(e => e.Key.Equals(key, StringComparison.OrdinalIgnoreCase));
            _entries.Add(new MemoryEntry { Key = key, Value = value, Category = category });
            return Task.CompletedTask;
        }
        public Task<bool> DeleteAsync(string key, CancellationToken ct = default) =>
            Task.FromResult(_entries.RemoveAll(e => e.Key.Equals(key, StringComparison.OrdinalIgnoreCase)) > 0);
    }

    private sealed class StaticRecipeStore : IRecipeStore
    {
        private readonly RecipeDefinition[] _recipes;
        public StaticRecipeStore(params RecipeDefinition[] recipes) => _recipes = recipes;
        public Task<IReadOnlyList<RecipeDefinition>> ListAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<RecipeDefinition>>(_recipes);
        public Task<RecipeDefinition?> GetAsync(string id, CancellationToken ct = default) =>
            Task.FromResult(_recipes.FirstOrDefault(r => r.Id.Equals(id, StringComparison.OrdinalIgnoreCase)));
        public Task SaveAsync(RecipeDefinition recipe, CancellationToken ct = default) => Task.CompletedTask;
        public Task<bool> DeleteAsync(string id, CancellationToken ct = default) => Task.FromResult(false);
    }

    private sealed class AlwaysPassChecks : IRecipeCheckEvaluator
    {
        public Task<StepResult> EvaluateAsync(RecipeCheck check, RecipeBindings bindings, CancellationToken ct) =>
            Task.FromResult(new StepResult(true, "ok"));
    }

    private sealed class EmptyTraceStore : ITraceStore
    {
        public Task RecordAsync(RecipeTrace trace, CancellationToken ct = default) => Task.CompletedTask;
        public Task<IReadOnlyList<RecipeTrace>> ListAsync(string? recipeId = null, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<RecipeTrace>>(Array.Empty<RecipeTrace>());
    }

    private sealed class DummyModel : IChatModelProvider
    {
        public Task<string> GetResponseAsync(string systemPrompt, string message, string? imagePath = null, CancellationToken ct = default) =>
            Task.FromResult("{\"recipe\":null}");
    }

    private sealed class EmptyRecipeStore : IRecipeStore
    {
        public Task<IReadOnlyList<RecipeDefinition>> ListAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<RecipeDefinition>>(Array.Empty<RecipeDefinition>());
        public Task<RecipeDefinition?> GetAsync(string id, CancellationToken cancellationToken = default) =>
            Task.FromResult<RecipeDefinition?>(null);
        public Task SaveAsync(RecipeDefinition recipe, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<bool> DeleteAsync(string id, CancellationToken cancellationToken = default) => Task.FromResult(false);
    }

    private sealed class AlwaysAllowPermissions : IPermissionService
    {
        public Task<PermissionResult> CheckAsync(string permission, string? target, CancellationToken cancellationToken = default) =>
            Task.FromResult(new PermissionResult(PermissionStates.Allowed, "ok"));

        public Task<PermissionResult> EnsureAsync(string permission, string? target, CancellationToken cancellationToken = default) =>
            Task.FromResult(new PermissionResult(PermissionStates.Allowed, "ok"));
    }
}
