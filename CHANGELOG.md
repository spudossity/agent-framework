# Changelog

## [0.6.0](https://github.com/spudossity/agent-framework/compare/v0.5.1...v0.6.0) (2027-01-02)


### Features

* **agent-chat:** OpenAI-compatible chat endpoint with per-user auth ([#131](https://github.com/spudossity/agent-framework/issues/131)) ([0e2f464](https://github.com/spudossity/agent-framework/commit/0e2f464295a24eb186327d5fe69de9375367cb1b))

## [0.5.1](https://github.com/spudossity/agent-framework/compare/v0.5.0...v0.5.1) (2027-01-01)


### Bug Fixes

* debounce Temporal readiness check ([#124](https://github.com/spudossity/agent-framework/issues/124)) ([1a7e004](https://github.com/spudossity/agent-framework/commit/1a7e00497d99789b43f0c8fdb17637b9842560c0))

## [0.5.0](https://github.com/spudossity/agent-framework/compare/v0.4.0...v0.5.0) (2026-12-31)


### Features

* **AgentSdk:** export Temporal SDK metrics through OpenTelemetry ([#115](https://github.com/spudossity/agent-framework/issues/115)) ([77fd8da](https://github.com/spudossity/agent-framework/commit/77fd8da14adf29511765e42522547f9f3523a935))

## [0.4.0](https://github.com/spudossity/agent-framework/compare/v0.3.1...v0.4.0) (2026-12-30)


### Features

* **steward:** schedule steward runs with Temporal ([#110](https://github.com/spudossity/agent-framework/issues/110)) ([53ff278](https://github.com/spudossity/agent-framework/commit/53ff27890d537e78cdfa89dd336132c7b109a417))


### Bug Fixes

* **steward:** never start a replacement while the old inner worker may still be polling ([#111](https://github.com/spudossity/agent-framework/issues/111)) ([331fb40](https://github.com/spudossity/agent-framework/commit/331fb4052c1997c66d395d3319e93f97794e7a1c))
* **steward:** retry Temporal worker connections and add heartbeats ([#106](https://github.com/spudossity/agent-framework/issues/106)) ([2103d11](https://github.com/spudossity/agent-framework/commit/2103d11ed20d3c38d472e740d00e27f3dac74cca))

## [0.3.1](https://github.com/spudossity/agent-framework/compare/v0.3.0...v0.3.1) (2026-12-30)


### Bug Fixes

* **mcp-gateway:** lower steward upstream response cap to 2 MiB ([#91](https://github.com/spudossity/agent-framework/issues/91)) ([9d3f765](https://github.com/spudossity/agent-framework/commit/9d3f76565d2ba0a854ecf66607e2938c49102598)), refs [#70](https://github.com/spudossity/agent-framework/issues/70)
* **orchestrator:** deserialize registry response async with cancellation ([#102](https://github.com/spudossity/agent-framework/issues/102)) ([204f20f](https://github.com/spudossity/agent-framework/commit/204f20f8fe4e9a24fc65ccead8dcdaf0e392d144))
* **orchestrator:** treat null registry name/card as malformed and fall back ([#88](https://github.com/spudossity/agent-framework/issues/88)) ([60a406f](https://github.com/spudossity/agent-framework/commit/60a406fbaac6e1ef5227951b512d6e461ab38bbf))
* **steward:** fail check_acr_mirrors on malformed or incomplete mirror config ([#90](https://github.com/spudossity/agent-framework/issues/90)) ([e1832a2](https://github.com/spudossity/agent-framework/commit/e1832a2e20dbd4c2354088eba4147a73717fcbf3))
* **steward:** mark run Failed on ApplicationFailure and stop retrying mirror config errors ([#100](https://github.com/spudossity/agent-framework/issues/100)) ([ece4b70](https://github.com/spudossity/agent-framework/commit/ece4b70624a7153ef8fbd7fd7416d88b22b6bfc5)), refs [#93](https://github.com/spudossity/agent-framework/issues/93)

## [0.3.0](https://github.com/spudossity/agent-framework/compare/v0.2.0...v0.3.0) (2026-12-23)


### Features

* **dependency-steward:** add A2A agent with triage_renovate_prs and check_acr_mirrors ([#74](https://github.com/spudossity/agent-framework/issues/74)) ([53ffced](https://github.com/spudossity/agent-framework/commit/53ffced425230a1acdf28106e21210a08eee6013))
* **mcp-gateway:** add GitHub and OSV tools for the dependency steward ([#63](https://github.com/spudossity/agent-framework/issues/63)) ([b552793](https://github.com/spudossity/agent-framework/commit/b55279329356c92385a5d1967f6dd567291803ea))

## [0.2.0](https://github.com/spudossity/agent-framework/compare/v0.1.1...v0.2.0) (2026-12-23)


### Features

* **orchestrator:** resolve peers via agent-registry with cache and fallback ([#53](https://github.com/spudossity/agent-framework/issues/53)) ([afca966](https://github.com/spudossity/agent-framework/commit/afca9661bcd6ca406b66dc8557b4cee3aaa87d33))

## [0.1.1](https://github.com/spudossity/agent-framework/compare/v0.1.0...v0.1.1) (2026-12-23)


### Bug Fixes

* **mcp-gateway:** fail closed on unparsable MCP bodies and enforce tool policy in the call-tool pipeline ([#48](https://github.com/spudossity/agent-framework/issues/48)) ([8ef4d08](https://github.com/spudossity/agent-framework/commit/8ef4d08e1f4e9172b6cba7bc073b7ead7b00313b))
* **sdk:** scope projected mcp-gateway token to the gateway endpoint ([#46](https://github.com/spudossity/agent-framework/issues/46)) ([3eee163](https://github.com/spudossity/agent-framework/commit/3eee1630e151ef434da50702245a9253f7d1064a))

## 0.1.0 (2026-12-22)


### Features

* Phase 1 vertical slice (orchestrator, specialist, cluster-meta, mcp-gateway) ([#25](https://github.com/spudossity/agent-framework/issues/25)) ([ad1721d](https://github.com/spudossity/agent-framework/commit/ad1721d0d3570510a7f043448c53480ddb5e537a))
* Phase 2 agent-registry, mcp-gateway TokenReview + ToolPolicy, and Temporal Signal approval gate ([#30](https://github.com/spudossity/agent-framework/issues/30)) ([69bae75](https://github.com/spudossity/agent-framework/commit/69bae7552ef27d6074e0f4245ec2a619348a3399))
* prefix Temporal WorkflowId with agent name and attach Search Attributes ([#31](https://github.com/spudossity/agent-framework/issues/31)) ([b08af09](https://github.com/spudossity/agent-framework/commit/b08af09c7b235364d8c7a7286cb9930e4069f5a1)), refs [#29](https://github.com/spudossity/agent-framework/issues/29)
* rewrite agent-framework in .NET 10 ([#13](https://github.com/spudossity/agent-framework/issues/13)) ([da542ed](https://github.com/spudossity/agent-framework/commit/da542ed19c33a7e1d9b9547ca8f4b65efd01bdad))
* wire release-please SemVer releases and ACR SemVer image tagging ([#33](https://github.com/spudossity/agent-framework/issues/33)) ([a1dc695](https://github.com/spudossity/agent-framework/commit/a1dc6957c6df8f4c05b7fecd2c5b82599ea940d3))


### Bug Fixes

* **agent-sdk:** tool-call history, safe polling delegation, budget and approval enforcement ([#11](https://github.com/spudossity/agent-framework/issues/11)) ([71b7e74](https://github.com/spudossity/agent-framework/commit/71b7e74752a898df7012745a6cec6b7e93984654)), refs [#7](https://github.com/spudossity/agent-framework/issues/7)
