// Copyright 2026 Google LLC
//
// Licensed under the Apache License, Version 2.0 (the "License");
// you may not use this file except in compliance with the License.
// You may obtain a copy of the License at
//
//     http://www.apache.org/licenses/LICENSE-2.0
//
// Unless required by applicable law or agreed to in writing, software
// distributed under the License is distributed on an "AS IS" BASIS,
// WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
// See the License for the specific language governing permissions and
// limitations under the License.

using System;
using GitHub.Runner.Common.Util;
using Xunit;

namespace GitHub.Runner.Common.Tests.Util
{
    public class NodeUtilL0
    {
        [Theory]
        [Trait("Level", "L0")]
        [Trait("Category", "Common")]
        [InlineData(null)]
        [InlineData("node24")]
        [InlineData("node20")]
        [InlineData("node16")]
        [InlineData("invalid")]
        public void InternalNodeVersionIsAlwaysNode24(string forcedVersion)
        {
            const string variable = "ACTIONS_RUNNER_FORCED_INTERNAL_NODE_VERSION";
            var originalValue = Environment.GetEnvironmentVariable(variable);
            try
            {
                Environment.SetEnvironmentVariable(variable, forcedVersion);

                Assert.Equal("node24", NodeUtil.GetInternalNodeVersion());
            }
            finally
            {
                Environment.SetEnvironmentVariable(variable, originalValue);
            }
        }

        [Fact]
        [Trait("Level", "L0")]
        [Trait("Category", "Common")]
        public void OnlyNode24IsBundled()
        {
            Assert.Equal(new[] { "node24" }, NodeUtil.BuiltInNodeVersions);
        }
    }
}
