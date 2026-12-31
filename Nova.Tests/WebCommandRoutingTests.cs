using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Nova.MacAgent.Computer.Web;
using Nova.Tests.Support;
using Xunit;
using static Nova.Tests.Support.Ui;

namespace Nova.Tests;

public class WebCommandRoutingTests
{
    [Fact]
    public void CapReadableText_TrimsNormalizesAndFlagsTruncation()
    {
        var shortRes = MacWebController.CapReadableText("  hello   world \n test  ", 200);
        Assert.Equal("hello world test", shortRes.Text);
        Assert.False(shortRes.Truncated);

        var longInput = new string('a', 350);
        var capped = MacWebController.CapReadableText(longInput, 200);
        Assert.Equal(200, capped.Text.Length);
        Assert.True(capped.Truncated);
    }

    [Fact]
    public async Task MacWebController_RoutesWebReadAndSwitchTabThroughExtensionBridge()
    {
        const int port = 5166;
        await using var bridge = new WebExtensionBridge(port);
        bridge.Start();

        using var client = new ClientWebSocket();
        await client.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/ws"), CancellationToken.None);
        for (var i = 0; i < 20 && !bridge.IsConnected; i++)
            await Task.Delay(25);
        Assert.True(bridge.IsConnected);

        var responder = Task.Run(async () =>
        {
            var buf = new byte[4096];
            for (var n = 0; n < 2; n++)
            {
                var res = await client.ReceiveAsync(buf, CancellationToken.None);
                using var doc = JsonDocument.Parse(Encoding.UTF8.GetString(buf, 0, res.Count));
                var id = doc.RootElement.GetProperty("id").GetString();
                var type = doc.RootElement.GetProperty("type").GetString();
                object payload = type == "web.read"
                    ? new { success = true, title = "Article", url = "https://example.org/a", text = "Main body text", truncated = false }
                    : new { success = true, tabId = 42, url = "https://example.org/a", title = "Article" };
                var reply = JsonSerializer.Serialize(new { id, success = true, payload });
                await client.SendAsync(Encoding.UTF8.GetBytes(reply), WebSocketMessageType.Text, true, CancellationToken.None);
            }
        });

        var controller = new MacWebController(bridge: bridge);
        var (readOk, readPayload) = await controller.ExecuteAsync("web.read", new Dictionary<string, string> { ["maxChars"] = "1000" });
        var (switchOk, switchPayload) = await controller.ExecuteAsync("web.switch_tab", new Dictionary<string, string> { ["url"] = "example.org" });
        await responder;

        Assert.True(readOk);
        Assert.Contains("\"text\":\"Main body text\"", readPayload);
        Assert.Contains("\"truncated\":false", readPayload);
        Assert.True(switchOk);
        Assert.Contains("\"tabId\":42", switchPayload);
    }

    [Fact]
    public async Task OpenSite_ReusesExistingTabViaSwitchTab_AndFallsBackToNewTabWhenAbsent()
    {
        // Case 1: existing tab present -> web.switch_tab (no web.navigate).
        var h1 = new Harness("Brave Browser");
        h1.Device.Add("Brave Browser", Window("OtherSite"));
        var activeUrl = "https://othersite.org/";
        var activeTitle = "OtherSite";

        h1.Device.Intercept = (_, type, args) =>
        {
            if (type == "web.inspect")
                return new Nova.Core.Commands.NovaCommandResult { Success = true, Message = $"{{\"success\":true,\"url\":\"{activeUrl}\",\"title\":\"{activeTitle}\",\"mediaPlaying\":false,\"elements\":[]}}" };
            if (type == "web.status")
                return new Nova.Core.Commands.NovaCommandResult { Success = true, Message = "{\"success\":true,\"tabs\":[{\"id\":99,\"title\":\"TargetSite\",\"url\":\"https://targetsite.com/\"}]}" };
            if (type == "web.switch_tab")
            {
                activeUrl = "https://targetsite.com/";
                activeTitle = "TargetSite";
                return new Nova.Core.Commands.NovaCommandResult { Success = true, Message = "{\"success\":true,\"tabId\":99}" };
            }
            return null;
        };

        h1.Ai.IntentResponses.Enqueue(IntentJson.Single("Brave Browser", "open targetsite.com", "open_website"));
        var res1 = await h1.RunAsync("open targetsite.com");

        Assert.True(res1.Success, res1.Message);
        Assert.Contains(h1.Device.Log, c => c.Type == "web.switch_tab" && c.Args.GetValueOrDefault("id") == "99");
        Assert.DoesNotContain(h1.Device.Log, c => c.Type == "web.navigate");

        // Case 2: empty tab list -> web.navigate with newTab=true.
        var h2 = new Harness("Brave Browser");
        h2.Device.Add("Brave Browser", Window("OtherSite"));
        var url2 = "https://othersite.org/";
        h2.Device.Intercept = (_, type, args) =>
        {
            if (type == "web.inspect")
                return new Nova.Core.Commands.NovaCommandResult { Success = true, Message = $"{{\"success\":true,\"url\":\"{url2}\",\"title\":\"Page\",\"mediaPlaying\":false,\"elements\":[]}}" };
            if (type == "web.status")
                return new Nova.Core.Commands.NovaCommandResult { Success = true, Message = "{\"success\":true,\"tabs\":[]}" };
            if (type == "web.navigate")
            {
                url2 = args["url"];
                return new Nova.Core.Commands.NovaCommandResult { Success = true, Message = "{\"success\":true,\"newTab\":true}" };
            }
            return null;
        };

        h2.Ai.IntentResponses.Enqueue(IntentJson.Single("Brave Browser", "open targetsite.com", "open_website"));
        var res2 = await h2.RunAsync("open targetsite.com");

        Assert.True(res2.Success, res2.Message);
        Assert.Contains(h2.Device.Log, c => c.Type == "web.navigate" && c.Args.GetValueOrDefault("newTab") == "true");
    }
}
