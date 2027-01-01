import assert from "node:assert/strict";
import test from "node:test";
import * as pulumi from "@pulumi/pulumi";
import { createNeonProvider, NeonDatabase, npgsqlConnectionString, type NeonDatabaseInputs } from "../neon.ts";

const inputs: NeonDatabaseInputs = {
    apiKey: "test-neon-key",
    orgId: "org_test",
    regionId: "aws-us-east-1",
    projectName: "omny-test",
    branchName: "omny-ci",
    databaseName: "neondb",
    roleName: "neondb_owner",
    pgVersion: 19,
    pooled: true,
    minCu: 0.25,
    maxCu: 2,
    suspendTimeoutSeconds: 300,
    deleteProjectOnDestroy: true
};

test("Neon resource creates a project, waits for its branch, and returns a pooled secret URI", async () => {
    const calls: Array<{ method: string; path: string; body?: unknown }> = [];
    const fetcher: typeof fetch = async (input, init) => {
        const url = new URL(input.toString());
        const method = init?.method ?? "GET";
        const body = init?.body ? JSON.parse(String(init.body)) as unknown : undefined;
        calls.push({ method, path: url.pathname + url.search, ...(body ? { body } : {}) });

        if (method === "GET" && url.pathname === "/api/v2/projects")
            return Response.json({ projects: [] });
        if (method === "POST" && url.pathname === "/api/v2/projects")
            return Response.json({ project: { id: "project_test", default_branch_id: "br_main" }, operations: [{ id: "op_project" }] });
        if (method === "GET" && url.pathname.endsWith("/operations/op_project"))
            return Response.json({ operation: { status: "finished" } });
        if (method === "GET" && url.pathname.endsWith("/branches"))
            return Response.json({ branches: [] });
        if (method === "POST" && url.pathname.endsWith("/branches"))
            return Response.json({ branch: { id: "br_ci", parent_id: "br_main" }, operations: [{ id: "op_branch" }] });
        if (method === "GET" && url.pathname.endsWith("/operations/op_branch"))
            return Response.json({ operation: { status: "finished" } });
        if (method === "GET" && url.pathname.endsWith("/connection_uri"))
            return Response.json({ uri: "postgresql://role:secret@db.example.test/neondb?sslmode=require" });
        if (method === "DELETE") return new Response(null, { status: 204 });
        return Response.json({ message: "unexpected request" }, { status: 500 });
    };

    const provider = createNeonProvider(fetcher);
    const result = await provider.create(inputs);
    assert.equal(result.id, "project_test/br_ci");
    assert.equal(result.outs?.connectionString, "postgresql://role:secret@db.example.test/neondb?sslmode=require");
    assert.equal(result.outs?.createdProject, true);
    assert.equal(result.outs?.createdBranch, true);
    assert.equal(calls.some(call => call.path.includes("pooled=true")), true);
    assert.deepEqual((calls.find(call => call.method === "POST" && call.path.endsWith("/branches"))?.body as {
        branch: { parent_id: string }; endpoints: Array<{ type: string; autoscaling_limit_min_cu: number }>;
    }).branch, { name: "omny-ci", parent_id: "br_main" });

    await provider.delete(result.id, result.outs!);
    assert.deepEqual(calls.slice(-2).map(call => [call.method, call.path]), [
        ["DELETE", "/api/v2/projects/project_test/branches/br_ci"],
        ["DELETE", "/api/v2/projects/project_test"]
    ]);
});

test("Neon resource rejects unsafe compute settings before making API calls", async () => {
    let requests = 0;
    const provider = createNeonProvider(async () => {
        requests++;
        return Response.json({});
    });
    const result = await provider.check?.({}, { ...inputs, minCu: 4, maxCu: 2 });
    assert.ok(result?.failures?.some(failure => failure.property === "maxCu"));
    assert.equal(requests, 0);
});

test("Neon resource adopts an exact project and branch without taking deletion ownership", async () => {
    const calls: string[] = [];
    const provider = createNeonProvider(async (input, init) => {
        const url = new URL(input.toString());
        const method = init?.method ?? "GET";
        calls.push(`${method} ${url.pathname}`);
        if (url.pathname === "/api/v2/projects")
            return Response.json({ projects: [{ id: "project_test", name: "omny-test", default_branch_id: "br_main" }] });
        if (url.pathname.endsWith("/branches"))
            return Response.json({ branches: [{ id: "br_ci", name: "omny-ci", parent_id: "br_main" }] });
        if (url.pathname.endsWith("/connection_uri"))
            return Response.json({ uri: "postgresql://role:secret@db.example.test/neondb?sslmode=require" });
        return Response.json({}, { status: 500 });
    });

    const result = await provider.create(inputs);
    assert.equal(result.outs?.createdProject, false);
    assert.equal(result.outs?.createdBranch, false);
    await provider.delete(result.id, result.outs!);
    assert.equal(calls.some(call => call.startsWith("DELETE ")), false);
});

test("Neon resource rolls back a project when branch provisioning fails", async () => {
    const calls: string[] = [];
    const provider = createNeonProvider(async (input, init) => {
        const url = new URL(input.toString());
        const method = init?.method ?? "GET";
        calls.push(`${method} ${url.pathname}`);
        if (method === "GET" && url.pathname === "/api/v2/projects") return Response.json({ projects: [] });
        if (method === "POST" && url.pathname === "/api/v2/projects")
            return Response.json({ project: { id: "project_test", default_branch_id: "br_main" } });
        if (method === "GET" && url.pathname.endsWith("/branches")) return Response.json({ branches: [] });
        if (method === "POST" && url.pathname.endsWith("/branches"))
            return Response.json({ branch: { id: "br_ci", parent_id: "br_main" }, operations: [{ id: "op_branch" }] });
        if (method === "GET" && url.pathname.endsWith("/operations/op_branch"))
            return Response.json({ operation: { status: "failed" } });
        if (method === "DELETE" && url.pathname === "/api/v2/projects/project_test")
            return new Response(null, { status: 204 });
        return Response.json({}, { status: 500 });
    });

    await assert.rejects(provider.create(inputs), /ended with status failed/);
    assert.equal(calls.at(-1), "DELETE /api/v2/projects/project_test");
});

test("the Neon URI becomes settings that Npgsql accepts", () => {
    assert.equal(npgsqlConnectionString("postgresql://owner:npg_abc123@ep-one-pooler.example.test/neondb?sslmode=require&channel_binding=require"),
        "Host=ep-one-pooler.example.test;Database=neondb;Username=owner;Password=npg_abc123;SSL Mode=VerifyFull");
    assert.equal(npgsqlConnectionString("postgresql://owner:a%3Bb%22c@db.example.test:6432/app"),
        'Host=db.example.test;Port=6432;Database=app;Username=owner;Password="a;b""c";SSL Mode=VerifyFull');
});

test("a stack can read the outputs of the Neon resource", () => {
    pulumi.runtime.setMocks({ newResource: args => ({ id: "one/two", state: args.inputs }), call: () => ({}) });
    const database = new NeonDatabase("database", inputs);
    for (const output of [database.projectId, database.defaultBranchId, database.branchId, database.connectionString])
        assert.ok(pulumi.Output.isInstance(output));
});

test("deploying again with the same settings keeps the database", async () => {
    const provider = createNeonProvider();
    const provisioned = { ...inputs, parentBranchId: "br_main", projectId: "project_test", defaultBranchId: "br_main",
        branchId: "br_ci", connectionString: "postgresql://db", createdProject: true, createdBranch: true };
    assert.deepEqual(await provider.diff!("project_test/br_ci", provisioned, inputs), { changes: false });
    assert.deepEqual((await provider.diff!("project_test/br_ci", provisioned, { ...inputs, pgVersion: 20 })).replaces, ["pgVersion"]);
});
