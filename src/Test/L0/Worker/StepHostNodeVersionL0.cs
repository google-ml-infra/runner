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

using GitHub.Runner.Worker;
using GitHub.Runner.Worker.Handlers;
using Moq;
using System.Threading.Tasks;
using Xunit;

namespace GitHub.Runner.Common.Tests.Worker
{
    public sealed class StepHostNodeVersionL0
    {
        [Fact]
        [Trait("Level", "L0")]
        [Trait("Category", "Worker")]
        public async Task DefaultStepHostUsesNode24()
        {
            var executionContext = new Mock<IExecutionContext>(MockBehavior.Strict);
            var stepHost = new DefaultStepHost();

            Assert.Equal("node24", await stepHost.DetermineNodeRuntimeVersion(executionContext.Object, "node24"));
            executionContext.VerifyNoOtherCalls();
        }
    }
}
