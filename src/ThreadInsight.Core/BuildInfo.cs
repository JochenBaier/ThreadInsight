// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

using System.Linq;
using System.Reflection;

namespace ThreadInsight.Core
{
    /// <summary>Which build this is: "0.1.0, a1b2c3d, built (date and time)" (the version, the git commit, "+changes" when the sources differed).</summary>
    public static class BuildInfo
    {
        public static string Version { get; } = typeof(BuildInfo).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().FirstOrDefault(a => a.Key == "Build")?.Value ?? "unknown";
    }
}
