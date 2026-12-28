using EarTrumpet.DataModel;
using EarTrumpet.Interop.Helpers;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Media;

namespace EarTrumpet.UI.Themes
{
    class BrushValueParser
    {
        private struct BrushCacheKey : IEquatable<BrushCacheKey>
        {
            public readonly string Value;
            public readonly string Scope;
            public readonly bool IsAppSource;
            public readonly bool IsLight;
            public readonly bool IsHighContrast;
            public readonly bool IsTransparencyEnabled;

            public BrushCacheKey(
                string value,
                string scope,
                bool isAppSource,
                bool isLight,
                bool isHighContrast,
                bool isTransparencyEnabled)
            {
                Value = value ?? string.Empty;
                Scope = scope ?? string.Empty;
                IsAppSource = isAppSource;
                IsLight = isLight;
                IsHighContrast = isHighContrast;
                IsTransparencyEnabled = isTransparencyEnabled;
            }

            public bool Equals(BrushCacheKey other)
            {
                return IsAppSource == other.IsAppSource &&
                       IsLight == other.IsLight &&
                       IsHighContrast == other.IsHighContrast &&
                       IsTransparencyEnabled == other.IsTransparencyEnabled &&
                       string.Equals(Value, other.Value, StringComparison.Ordinal) &&
                       string.Equals(Scope, other.Scope, StringComparison.Ordinal);
            }

            public override bool Equals(object obj)
            {
                return obj is BrushCacheKey && Equals((BrushCacheKey)obj);
            }

            public override int GetHashCode()
            {
                unchecked
                {
                    int hash = 17;
                    hash = hash * 31 + StringComparer.Ordinal.GetHashCode(Value);
                    hash = hash * 31 + StringComparer.Ordinal.GetHashCode(Scope);
                    hash = hash * 31 + (IsAppSource ? 1 : 0);
                    hash = hash * 31 + (IsLight ? 2 : 0);
                    hash = hash * 31 + (IsHighContrast ? 4 : 0);
                    hash = hash * 31 + (IsTransparencyEnabled ? 8 : 0);
                    return hash;
                }
            }
        }

        private static readonly ConcurrentDictionary<BrushCacheKey, SolidColorBrush> s_cache =
            new ConcurrentDictionary<BrushCacheKey, SolidColorBrush>();

        public static void ClearCache()
        {
            s_cache.Clear();
        }

        public static SolidColorBrush Parse(DependencyObject element, string value)
        {
            bool isAppSource = Options.GetSource(element) == Options.SourceKind.App;
            bool isLight = isAppSource ? SystemSettings.IsLightTheme : SystemSettings.IsSystemLightTheme;
            var cacheKey = new BrushCacheKey(
                value,
                Options.GetScope(element),
                isAppSource,
                isLight,
                SystemParameters.HighContrast,
                SystemSettings.IsTransparencyEnabled);

            SolidColorBrush cached;
            if (s_cache.TryGetValue(cacheKey, out cached))
            {
                return cached;
            }

            SolidColorBrush brush = ParseCore(element, value, isLight);
            if (brush != null && brush.CanFreeze)
            {
                brush.Freeze();
            }

            s_cache[cacheKey] = brush;
            return brush;
        }

        private static SolidColorBrush ParseCore(DependencyObject element, string value, bool isLight)
        {
            try
            {
                Dictionary<string, Dictionary<string, string>> fullMap = new Dictionary<string, Dictionary<string, string>>();
                // Transparent
                // Theme=Transparent
                // Flyout:Theme=Transparent, HighContrast=Window
                foreach (var commaValue in value.Split(','))
                {
                    // Transparent
                    // Theme=Transparent
                    // Flyout:Theme=Transparent
                    var segment = commaValue.Trim();
                    var scope = "";
                    if (segment.IndexOf(':') > -1)
                    {
                        var colonSplit = segment.Split(':');
                        scope = colonSplit[0];
                        segment = colonSplit[1];
                    }
                    if (!fullMap.ContainsKey(scope))
                    {
                        fullMap[scope] = new Dictionary<string, string>();
                    }

                    // Transparent
                    // Theme=Transparent
                    var equalsSplit = segment.Split('=');
                    var key = equalsSplit.Length == 1 ? "" : equalsSplit[0];
                    var color = equalsSplit.Length == 1 ? equalsSplit[0] : equalsSplit[1];
                    fullMap[scope][key] = color;
                }

                // Search for Refs in either the elementScope of deault map.
                var elementScope = Options.GetScope(element);
                var searchKey = "";
                if (fullMap.ContainsKey(elementScope))
                {
                    if (fullMap[elementScope].ContainsKey(""))
                    {
                        searchKey = fullMap[elementScope][""];
                    }
                }
                else
                {
                    if (fullMap[""].ContainsKey(""))
                    {
                        searchKey = fullMap[""][""];
                    }
                }

                if (searchKey != "")
                {
                    SolidColorBrush outRef;
                    if (FindReference(element, searchKey, out outRef))
                    {
                        return outRef;
                    }
                }

                // Pick the color considering theme.
                var map = fullMap.ContainsKey(elementScope) ? fullMap[elementScope] : fullMap[""];
                string colorName;
                if (SystemParameters.HighContrast)
                {
                    if (map.ContainsKey(""))
                    {
                        colorName = map[""];
                    }
                    else if (map.ContainsKey("HighContrast"))
                    {
                        colorName = map["HighContrast"];
                    }
                    else if (map.ContainsKey("Theme"))
                    {
                        colorName = map["Theme"].Replace("{Theme}", "Light");
                    }
                    else if (map.ContainsKey("Light"))
                    {
                        colorName = map["Light"];
                    }
                    else
                    {
                        throw new NotImplementedException($"BrushValueParser: '{value}'");
                    }
                }
                else
                {
                    if (map.ContainsKey(""))
                    {
                        colorName = map[""];
                    }
                    else if (map.ContainsKey("Theme"))
                    {
                        colorName = map["Theme"].Replace("{Theme}", isLight ? "Light" : "Dark");
                    }
                    else if (map.ContainsKey("Light") && isLight)
                    {
                        colorName = map["Light"];
                    }
                    else if (map.ContainsKey("Dark") && !isLight)
                    {
                        colorName = map["Dark"];
                    }
                    else
                    {
                        throw new NotImplementedException($"BrushValueParser: '{value}'");
                    }
                }

                SolidColorBrush reference;
                if (FindReference(element, colorName, out reference))
                {
                    return reference;
                }

                // Lookup the color
                Color ret;
                double opacity;
                colorName = ParseOpacityFromColor(colorName, out opacity);
                if (colorName[0] == '#')
                {
                    ret = (Color)ColorConverter.ConvertFromString(colorName);
                }
                else
                {
                    Color color;
                    if (!ImmersiveSystemColors.TryLookup($"Immersive{colorName}", out color))
                    {
                        var info = typeof(Colors).GetProperty(colorName, System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public);
                        if (info == null)
                        {
                            info = typeof(SystemColors).GetProperty(colorName + "Color", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public);
                        }

                        if (info != null)
                        {
                            ret = (Color)info.GetValue(null, null);
                        }
                        else
                        {
                            // We don't expect to be here but are seeing on some machines that the template loading fails here.
                            // But it will succeed when the element Loaded is called.
                            ret = Colors.HotPink;
                            Trace.WriteLine($"## BrushValueParser Parse FAILED ## '{value}' {element}");
                        }
                    }
                    else
                    {
                        ret = color;
                    }
                }

                if (opacity > 0)
                {
                    ret.A = (byte)(opacity * 255);
                }
                return new SolidColorBrush(ret);
            }
            catch (Exception ex)
            {
                throw new Exception($"BrushValueParser Error: '{value}' {element}", ex);
            }
        }

        private static bool FindReference(DependencyObject element, string searchKey, out SolidColorBrush outRef)
        {
            bool isLight = Options.GetSource(element) == Options.SourceKind.App ? SystemSettings.IsLightTheme : SystemSettings.IsSystemLightTheme;
            var reference = Manager.Current.References.FirstOrDefault(r => r.Key == searchKey.Split('/')[0]);
            if (reference != null)
            {
                if (reference.Value != null)
                {
                    outRef = ParseCore(element, reference.Value, isLight);
                    return true;
                }
                else
                {
                    var tab = new Dictionary<Rule.Kind, bool>();
                    tab.Add(Rule.Kind.Any, true);
                    tab.Add(Rule.Kind.HighContrast, SystemParameters.HighContrast);
                    tab.Add(Rule.Kind.LightTheme, isLight);
                    tab.Add(Rule.Kind.Transparency, SystemSettings.IsTransparencyEnabled && !SystemParameters.HighContrast);
                    tab.Add(Rule.Kind.UseAccentColor, SystemSettings.UseAccentColor && !isLight && !SystemParameters.HighContrast);
                    tab.Add(Rule.Kind.UseAccentColorOnWindowBorders, SystemSettings.UseAccentColorOnWindowBorders);
                    tab.Add(Rule.Kind.AccentPolicySupportsTintColor, AccentPolicyLibrary.AccentPolicySupportsTintColor);

                    Func<List<Rule>, string> ParseRule = null;
                    ParseRule = ruleList =>
                    {
                        var ret = ruleList.Where(
                            rule => tab[rule.On]).Select(
                            rule => (rule.Value != null) ? rule.Value : ParseRule(rule.Rules)).FirstOrDefault();
                        return ret != null ? ret : throw new NotImplementedException("Rule type not found");
                    };

                    string opacities = "";
                    var oItems = searchKey.Split('/').Skip(1).ToArray();
                    if (oItems.Length == 0)
                    {
                        // Nothing to do.
                    }
                    else if (oItems.Length == 1)
                    {
                        opacities = $"/{oItems[0]}";
                    }
                    else
                    {
                        opacities = $"/{oItems[0]}/{oItems[1]}";
                    }
                    outRef = ParseCore(element, ParseRule(reference.Rules) + opacities, isLight);
                    return true;
                }
            }
            outRef = null;
            return false;
        }

        // ColorName
        // ColorName/0.0
        // ColorName/0.0/0.0
        private static string ParseOpacityFromColor(string colorName, out double desiredOpacity)
        {
            double opacity = 0;
            double opacityNoTransparency = 0;

            var parts = colorName.Split('/');
            if (parts.Length == 1)
            {
                // Nothing to do.
            }
            else if (parts.Length == 2)
            {
                opacity = double.Parse(parts[1], CultureInfo.InvariantCulture);
                colorName = parts[0];
            }
            else if (parts.Length == 3)
            {
                opacity = double.Parse(parts[1], CultureInfo.InvariantCulture);
                opacityNoTransparency = double.Parse(parts[2], CultureInfo.InvariantCulture);
                colorName = parts[0];
            }
            else
            {
                throw new NotImplementedException("bad number of /");
            }

            desiredOpacity = SystemSettings.IsTransparencyEnabled && !SystemParameters.HighContrast ? opacity : (opacityNoTransparency > 0 ? opacityNoTransparency : opacity);
            return colorName;
        }
    }
}
