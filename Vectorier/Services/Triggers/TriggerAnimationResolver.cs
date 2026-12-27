using System;
using System.Collections.Generic;
using System.Linq;
using System.Xml.Linq;
using Vectorier.Gameplay.Animation;

namespace Vectorier.Services.Triggers;

/// <summary>A &lt;ForceAnimation&gt; a trigger runs, with its values resolved.</summary>
/// <param name="Animation">The move's name (empty when it could not be resolved).</param>
/// <param name="Frame">Start frame; -1 = the move's FirstFrame (the game's default).</param>
/// <param name="Reversed">Reversed="1".</param>
/// <param name="OnExit">The loop fires when the model leaves the trigger (Exit) rather than when it enters.</param>
/// <param name="LoopName">The loop it is in (for messages).</param>
public sealed record TriggerForcedAnimation(string Animation, int Frame, bool Reversed, bool OnExit, string LoopName);

/// <summary>
/// Finds the &lt;ForceAnimation&gt; actions a trigger runs, the way the game reads its &lt;Content&gt;: its own
/// loops and those of its &lt;Template&gt; (TriggerTemplates.xml), loops / events / actions taken from another
/// template ("Template.Loop"), and values read from the trigger's variables ("_AnimName" → the &lt;Init&gt;
/// SetVariable, else the loop's &lt;Using&gt; DefaultValue).
/// </summary>
public static class TriggerAnimationResolver
{
    private const int MaxDepth = 16;

    public static List<TriggerForcedAnimation> Find(string contentXml, XElement? templatesRoot)
    {
        var result = new List<TriggerForcedAnimation>();
        XElement content;
        try
        {
            content = XElement.Parse("<Content>" + (contentXml ?? string.Empty) + "</Content>");
        }
        catch
        {
            return result;
        }

        var templates = IndexTemplates(templatesRoot);
        var loops = ReadLoops(content, templates, out var vars);
        foreach (var loop in loops)
        {
            var resolved = ResolveLoop(loop, templates, 0);
            if (resolved == null)
                continue;
            var events = Section(resolved, "Events", templates);
            bool enter = events.Any(e => e.Name.LocalName is "Enter" or "Collision");
            bool exit = events.Any(e => e.Name.LocalName == "Exit");
            foreach (var action in Section(resolved, "Actions", templates).Where(a => a.Name.LocalName == "ForceAnimation"))
            {
                var usingDefaults = UsingDefaults(resolved, loop, action.Parent?.Parent);
                string name = Value((string?)action.Attribute("Name"), vars, usingDefaults) ?? string.Empty;
                string frameText = Value((string?)action.Attribute("Frame") ?? "-1", vars, usingDefaults) ?? "-1";
                string reversedText = Value((string?)action.Attribute("Reversed") ?? "0", vars, usingDefaults) ?? "0";
                int frame = int.TryParse(frameText, out int f) ? f : -1;
                bool reversed = int.TryParse(reversedText, out int r) && r == 1;
                result.Add(new TriggerForcedAnimation(name, frame, reversed, exit && !enter, (string?)loop.Attribute("Name") ?? string.Empty));
            }
        }
        return result;
    }

    internal static Dictionary<string, XElement> IndexTemplates(XElement? templatesRoot)
    {
        var templates = new Dictionary<string, XElement>(StringComparer.Ordinal);
        foreach (var t in templatesRoot?.Elements("Template") ?? Enumerable.Empty<XElement>())
        {
            if ((string?)t.Attribute("Name") is { Length: > 0 } name)
                templates.TryAdd(name, t);
        }

        return templates;
    }

    private static List<XElement> ReadLoops(XElement content, Dictionary<string, XElement> templates, out Dictionary<string, string> vars)
    {
        // Variables: the template's <Init> first, the trigger's own <Init> over them.
        vars = new Dictionary<string, string>(StringComparer.Ordinal);
        var loops = new List<XElement>();
        foreach (var use in content.Elements("Template"))
        {
            if ((string?)use.Attribute("Name") is { } name && templates.TryGetValue(name, out var template))
            {
                ReadInit(template.Element("Init"), vars);
                loops.AddRange(template.Elements("Loop"));
            }
        }
        ReadInit(content.Element("Init"), vars);
        loops.AddRange(content.Elements("Loop"));

        return loops;
    }

    // Copy just the runner's loops into the temporary level.
    internal static bool PrepareGameplayTrigger(XElement trigger, Dictionary<string, XElement> templates)
    {
        if (trigger.Element("Content") is not { } content)
            return false;
        var loops = ReadLoops(content, templates, out var vars);
        vars.TryAdd("$AI", "0");
        vars.TryAdd("$Node", "COM");
        vars.TryAdd("$Active", "1");
        if (vars["$AI"] is not ("0" or "-1") || vars["$Active"] == "0")
            return false;

        var init = new XElement("Init", vars.Select(v => new XElement("SetVariable",
            new XAttribute("Name", v.Key), new XAttribute("Value", v.Value))));
        content.ReplaceNodes(init);
        foreach (var loop in loops)
        {
            if (ResolveLoop(loop, templates, 0) is not { } source)
                continue;
            var actions = new XElement("Actions");
            foreach (var action in Section(source, "Actions", templates))
            {
                if (action.Name.LocalName is not ("ForceAnimation" or "Press" or "Control"))
                    continue;
                var defaults = UsingDefaults(source, loop, action.Parent?.Parent);
                var copy = new XElement(action.Name, action.Attributes());
                foreach (var attr in copy.Attributes())
                {
                    if (attr.Value.StartsWith('_') && !attr.Value.StartsWith("_$") &&
                        Value(attr.Value, vars, defaults) is { } value)
                        attr.Value = value;
                }
                if (copy.Attribute("Model") == null)
                    copy.SetAttributeValue("Model", "_$Model");
                bool valid = copy.Name.LocalName switch
                {
                    "ForceAnimation" => Animations.Animation.ContainsKey((string?)copy.Attribute("Name") ?? string.Empty),
                    "Press" => (string?)copy.Attribute("Key") is "Up" or "Down" or "Left" or "Right" or "_$Key",
                    "Control" => (string?)copy.Attribute("Switch") is "On" or "Off",
                    _ => false,
                };
                if (valid)
                    actions.Add(copy);
            }
            if (!actions.HasElements)
                continue;
            var events = Section(source, "Events", templates)
                .Where(e => e.Name.LocalName is "Enter" or "Exit" or "Collision" or "Line" or "KeyPressed").ToList();
            if (events.Count == 0)
                continue;
            var conditions = Section(source, "Conditions", templates);
            if (source.Element("Conditions") is { } check && (check.HasElements || check.HasAttributes) && conditions.Count == 0)
                continue;
            // Never let an unresolved nested condition turn into an unconditional action.
            if (conditions.SelectMany(c => c.DescendantsAndSelf()).Any(c => c.Name == "ConditionBlock" || c.Attribute("Template") != null))
                continue;
            content.Add(new XElement("Loop", new XElement("Events", events), new XElement("Conditions", conditions), actions));
        }
        return content.Element("Loop") != null;
    }

    private static void ReadInit(XElement? init, Dictionary<string, string> vars)
    {
        foreach (var set in init?.Elements("SetVariable") ?? Enumerable.Empty<XElement>())
        {
            if ((string?)set.Attribute("Name") is { Length: > 0 } name)
                vars[name] = (string?)set.Attribute("Value") ?? string.Empty;
        }
    }

    /// <summary>A loop written as &lt;Loop Template="Template.Loop"/&gt; is that template's loop.</summary>
    private static XElement? ResolveLoop(XElement loop, Dictionary<string, XElement> templates, int depth)
    {
        if (depth > MaxDepth)
            return null;
        if ((string?)loop.Attribute("Template") is not { Length: > 0 } reference)
            return loop;
        var target = FindTemplateLoop(reference, templates);
        return target == null ? null : ResolveLoop(target, templates, depth + 1);
    }

    private static XElement? FindTemplateLoop(string reference, Dictionary<string, XElement> templates)
    {
        int dot = reference.IndexOf('.');
        if (dot <= 0 || !templates.TryGetValue(reference[..dot], out var template))
            return null;
        string loopName = reference[(dot + 1)..];
        return template.Elements("Loop").FirstOrDefault(l => (string?)l.Attribute("Name") == loopName);
    }

    // Resolve section references and inline blocks before filtering the actions.
    private static List<XElement> Section(XElement loop, string section, Dictionary<string, XElement> templates)
    {
        var list = new List<XElement>();
        var block = section[..^1] + "Block";
        var path = new HashSet<XElement>();
        if (!Append(loop) && section == "Conditions")
            list.Clear();
        return list;

        bool Append(XElement source)
        {
            if (path.Count >= MaxDepth || !path.Add(source))
                return false;
            var element = source.Element(section);
            bool valid = element != null;
            if (element != null)
            {
                if (element.Attribute("Template") is { } reference)
                    valid = Include(reference.Value);
                foreach (var child in element.Elements())
                {
                    if (child.Name == block)
                        valid &= Include((string?)child.Attribute("Template") ?? string.Empty);
                    else
                        list.Add(child);
                }
            }
            path.Remove(source);
            return valid;
        }

        bool Include(string reference)
            => FindTemplateLoop(reference, templates) is { } target &&
               ResolveLoop(target, templates, 0) is { } resolved && Append(resolved);
    }

    private static Dictionary<string, string> UsingDefaults(params XElement?[] sources)
    {
        var defaults = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var source in sources)
        {
            foreach (var v in source?.Element("Using")?.Elements("Variable") ?? Enumerable.Empty<XElement>())
            {
                if ((string?)v.Attribute("Name") is { Length: > 0 } name)
                    defaults.TryAdd(name, (string?)v.Attribute("DefaultValue") ?? string.Empty);
            }
        }
        return defaults;
    }

    /// <summary>A literal, or "_Name": the variable's value (Init, then the Using default). Null when unknown.</summary>
    private static string? Value(string? raw, Dictionary<string, string> vars, Dictionary<string, string> defaults)
    {
        if (raw == null)
            return null;
        if (!raw.StartsWith('_'))
            return raw;
        string name = raw[1..];
        if (vars.TryGetValue(name, out var value))
            return value;
        return defaults.TryGetValue(name, out var def) ? def : null;
    }
}
