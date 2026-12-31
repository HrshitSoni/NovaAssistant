using Nova.Core.Computer;
using static Nova.Tests.Support.Ui;

namespace Nova.Tests.Support;

/// <summary>A tiny stateful browser: tabs, a New Tab button, a focusable address field, Enter to navigate.</summary>
public sealed class FakeBrowser
{
    public sealed class Tab { public string Title { get; set; } = ""; public string Url { get; set; } = ""; }

    public List<Tab> Tabs { get; } = new() { new Tab { Title = "Start Page", Url = "about:start" } };
    public int Active { get; private set; }
    public int NewTabPresses { get; private set; }
    public int EnterPresses { get; private set; }
    private bool _addressFocused;
    private string _address = "about:start";
    private FakeApp _app = null!;

    public void Attach(FakeDevice device, string name = "Google Chrome")
    {
        _app = device.Add(name);
        Rebuild();
        device.OnPress = (_, _, element) =>
        {
            if (element.Role == "AXButton" && element.Title == "New Tab")
            {
                NewTabPresses++;
                Tabs.Add(new Tab { Title = "New Tab" });
                Active = Tabs.Count - 1;
                _address = "";
                _addressFocused = true;
                Rebuild();
            }
            return PressResult.Ok;
        };
        device.OnKey = (_, app, key) =>
        {
            if (key == "enter")
            {
                EnterPresses++;
                var url = app.Elements.First(e => e.Role == "AXTextField").Value;
                Tabs[Active].Url = url;
                Tabs[Active].Title = new Uri(url).Host + " - loaded";
                _address = url;
                _addressFocused = false;
                Rebuild();
            }
            return null;
        };
    }

    private void Rebuild()
    {
        var elements = new List<AccessibilityElement> { Window(Tabs[Active].Title) };
        elements.Add(Button("New Tab"));
        for (var i = 0; i < Tabs.Count; i++)
        {
            var tab = E("AXRadioButton", Tabs[i].Title, depth: 1, selected: i == Active, actions: "AXPress");
            tab.SubRole = "AXTabButton";
            elements.Add(tab);
        }
        elements.Add(E("AXTextField", "Address and search bar", value: _address, focused: _addressFocused));
        _app.Elements = elements;
    }
}
