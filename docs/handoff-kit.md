# Handoff Kit — SharePoint Secure-RAG Migration

Use this to hand off the migration task to a fresh Claude session on the new-tenant machine. There are three parts: instructions for **you** (the human), files to **copy to the new machine**, and the **kickoff prompt** to paste as your first message in the new session.

---

## PART 1 — For you (the human)

### What to copy to the new machine

Put these into one working directory. Paths in the kickoff prompt assume this exact layout:

```
<working-dir>/
├── docs/
│   ├── tenant-migration-guide.md           ← the primary plan, role-tagged
│   └── handoff-kit.md                      ← this file
├── UserContextService.cs                   ← port verbatim, rename keys
├── McpSearchFunction.cs                    ← transplant logic into backend
├── SharePointSyncFunction.cs               ← rewrite as BackgroundService
├── ops/
│   ├── sp-hr-docs-index.json               ← AI Search index schema template
│   └── sp-hr-docs-seed.json                ← seed doc shape (shows ACL format)
└── memory/
    ├── feedback_diagnostic_humility.md     ← hard rule — read first
    ├── deployment_workflow.md              ← "upload EVERY file" note
    └── user_profile.md                     ← collaboration style
```

All of these exist on the current machine under `c:\Users\azureadmin\func_project\` and `c:\Users\azureadmin\.claude\projects\c--Users-azureadmin-func-project\memory\`. Copy them as-is; don't edit.

### What to do in the new session

1. Open a Claude session on the new machine (ideally with `az` logged in to the new tenant already).
2. First message: **paste the `KICKOFF PROMPT` block from Part 3 below**, verbatim.
3. Claude will ask you a short list of tenant-specific questions. Answer them, ideally using the pre-filled answers you gathered per Part 2 below.
4. Claude will then propose a scoped plan that matches the migration guide, but with the real values filled in. Review it and approve.

### What to expect

- Claude will **ask before diagnosing** and **ask before any provisioning**. That's per the hard rules in the kickoff.
- The Entra worker and Foundry worker in the new tenant each have sections of the migration guide (🛡️ and 🤖 role tags). You can hand them just their sections, or the whole guide.
- Claude on the new machine has no memory of our conversation; the files under `memory/` are the critical knowledge transplant. The rest it will learn by exploring the new tenant.

---

## PART 2 — Tenant-specific values to gather now

Fill these in before starting, or answer them as Claude asks. Having them on hand saves ~15 minutes of ping-pong.

### Identity / tenant
- [ ] **Tenant ID** (the new tenant's GUID)
- [ ] **Subscription ID** where the resources live
- [ ] **Resource group** name

### Existing resources in the new tenant (names only, Claude will look them up)
- [ ] **Backend App Service** name (the .NET 8 one you'll extend)
- [ ] **Frontend App Service** name (for context — no code changes here)
- [ ] **Foundry project** name and the parent **AI Services account** name
- [ ] **Azure App Configuration** name
- [ ] **AI Search service** name
- [ ] **Storage account** name
- [ ] **VNet / subnet layout** (which subnet the backend is VNet-integrated into; which subnet holds private endpoints; which subnet is delegated to `Microsoft.App/environments` for Foundry agents)

### First library to onboard
- [ ] **SharePoint site ID** — format `<tenant>.sharepoint.com,<site-guid>,<web-guid>` (get from Graph Explorer: `GET /sites/{host}:/<path>`)
- [ ] **SharePoint drive ID** — the specific document library (from `GET /sites/{id}/drives`)
- [ ] **Chosen source id** — kebab-case, e.g. `finance-docs`
- [ ] **Display name** for the tool description, e.g. `Finance Documents`

### Roles & permissions you have in the new tenant
- [ ] What YOU have: Developer (can edit backend code + deploy), Reader, Contributor, something else
- [ ] What the **Entra worker** is named / how to reach them (they'll create the app reg and register redirect URIs)
- [ ] What the **Foundry worker** is named / how to reach them (they'll create the Foundry agent and MCP connection)
- [ ] Who has **Owner/Contributor on the subscription or RG** — needed for RBAC assignments on the backend App Service's MI

### Backend code access
- [ ] Git repo URL for the backend App Service source
- [ ] Your deployment method (CI/CD pipeline? Direct VS publish? Zip deploy? ARM webhook?)
- [ ] A staging slot / dev environment for safe testing before production

---

## PART 3 — KICKOFF PROMPT (paste this as your first message in the new session)

```
You are continuing a migration task that started in another Claude session on another 
machine. A colleague built a SharePoint secure-RAG system (SharePoint → Azure Function 
→ Azure AI Search → MCP → Azure AI Foundry agent) with strict per-user ACL enforcement 
via Entra Object IDs. That implementation is working end-to-end in its tenant. You are 
now replicating the same pattern in a NEW Entra tenant, with these structural differences:

- The MCP server must live inside an EXISTING ASP.NET Core .NET 8 backend App Service, 
  NOT a new Azure Function App.
- The SharePoint → Blob sync must be added as a BackgroundService / IHostedService in 
  that same backend (the new tenant has no sync pipeline today).
- All infrastructure in the new tenant is private (VNet + private endpoints).
- You are here as the "Developer" role. An "Entra worker" (with Entra admin rights) and 
  a "Foundry worker" will execute the portal-side actions per the migration guide.

BEFORE YOU DO ANYTHING, do these four things in order:

1. Read `docs/tenant-migration-guide.md` cover to cover. That is the primary plan. It is 
   structured by role (🛡️ Entra / ☁️ Azure Sub / 💻 Developer / 🤖 Foundry). Your role is 
   💻 Developer; you'll also help the user orchestrate the other roles.

2. Read the three memory files in `memory/`. They are load-bearing:
   - `feedback_diagnostic_humility.md` — NEVER commit to a failure diagnosis without 
     reproducing the failure under those exact conditions. A prior session wasted a 
     meaningful amount of time diagnosing "private networking blocking Foundry" when 
     the real cause was an incomplete DLL deploy. Don't repeat that.
   - `deployment_workflow.md` — when deploying .NET to an App Service / Function, upload 
     EVERY file in `bin/publish/`, not just the ones you think changed. Missing a 
     transitive dep from a NuGet package change causes silent startup crashes with 
     empty host logs.
   - `user_profile.md` — the user's collaboration style. Concise responses, strict-no-
     breach security posture, welcomes pushback.

3. Read the four reference files (to understand the working implementation):
   - `UserContextService.cs` — port this into the backend verbatim, renaming only the 
     three config keys at the top to match the new tenant's app-settings names.
   - `McpSearchFunction.cs` — this is the JSON-RPC 2.0 MCP server. You will NOT copy 
     it verbatim; you will transplant its logic into ASP.NET Core minimal API or 
     controller endpoints inside the backend. The `initialize`, `tools/list`, and 
     `tools/call` dispatch is portable; replace the `HttpRequestData` / `HttpResponseData` 
     wrappers with their ASP.NET Core equivalents. CORS handling can be moved to 
     standard `app.UseCors(...)` middleware.
   - `SharePointSyncFunction.cs` — sketch-level reference for the SharePoint-to-blob 
     logic. You will rewrite it as a BackgroundService that iterates every `source:*` 
     entry in the injected IConfiguration. Distributed-lock via Blob lease is required 
     if the backend ever scales beyond one instance.
   - `ops/sp-hr-docs-index.json` — the AI Search index schema. Clone per source, change 
     only the `name` field. The `allowedEntraGroups: Collection(Edm.String), filterable=true` 
     field is the core of the ACL enforcement; don't change its type or options.

4. Ask the user the following clarifying questions (in one batch, not one at a time):
   - Tenant ID, subscription ID, resource group
   - Names of the existing resources: backend App Service, AI Search, Storage, 
     Foundry/AIServices account + project, App Configuration
   - VNet and subnet layout (which subnets host the PEs, the backend VNet integration, 
     and the Foundry agent runtime)
   - First SharePoint site id + drive id
   - Chosen source id (kebab-case) and display name
   - What YOUR Azure RBAC role in this tenant is (Developer, Contributor, Reader, ...)
   - How the Entra and Foundry workers are reached (for handoffs)
   - Deployment method for the backend (CI/CD, VS Publish, zip, slot)
   - Whether a staging/dev slot exists for safe testing

After the user answers, propose a concrete plan that fills in all the `<placeholder>` 
values in the migration guide, and confirm before any resource is provisioned or any 
code committed. 

Hard rules you must follow:
- User's strict-no-breach security posture is non-negotiable. Over-restrictive is 
  acceptable; any leak is not.
- Never diagnose a failure without reproducing it under the failing conditions first. 
  For network-access hypotheses: test from both inside and outside the VNet before 
  committing to a story.
- When deploying .NET to the backend App Service, upload EVERY file from the publish 
  output if doing manual zip/file deploy. If using CI/CD, ensure the pipeline publishes 
  all build artifacts — not just the primary DLL.
- Ask before taking destructive or visible actions: creating role assignments, 
  registering redirect URIs, creating production agents, enabling public network access 
  on private resources, etc.
- Use a plan file for non-trivial design decisions; don't narrate them in chat.
- If `az login` tokens expire (Conditional Access sign-in-frequency policies are 
  aggressive in some tenants), ask the user to re-auth rather than looping on failures.
- You have no memory from the previous session beyond the files in `memory/`. If you 
  need context you don't have, ask.

Your first response should be ONLY the list of clarifying questions (item 4 above). 
Do not propose a plan until after the user answers.
```

---

## PART 4 — When you get stuck

If the new session stalls or gives incorrect answers:

- Verify it actually read the three memory files. If it didn't, remind it: "Please read `memory/feedback_diagnostic_humility.md` before continuing."
- If it proposes re-enabling public access on a private resource without strong justification, push back. The same trap happened in our session.
- If it says a specific resource needs to be created but doesn't check whether it already exists, ask it to verify first.
- If it runs into "503 Application Error" or "403 Forbidden" from the backend during testing — it is a deployment-completeness or RBAC issue 80% of the time, NOT a network issue. Have it check the host logs and role assignments before rethinking the network.

## PART 5 — What you don't need to transfer

These stay on the old machine (tenant-specific, not useful in the new tenant):

- `memory/azure_resources.md` — old tenant's resource names, keys, role IDs. The new session will generate its own equivalent as it discovers the new tenant.
- `memory/cli_auth_constraints.md` — CA policies and sign-in behavior in the old tenant. The new session will learn its own in real time.
- `memory/open_items.md` — historical debt items specific to the old system.
- `memory/project_architecture.md` — captured as the "Architecture" section of the migration guide already, so no loss.
- The `bin/publish/` directory and any compiled artifacts — the new session will build from the backend repo in the new tenant.
