import { spawnSync } from 'node:child_process';
import { existsSync, rmSync } from 'node:fs';
import { fileURLToPath } from 'node:url';

const testProject = 'MyProject.Api.Tests';
const project = fileURLToPath(
	new URL(`../../backend/tests/${testProject}/${testProject}.csproj`, import.meta.url)
);
const spec = fileURLToPath(new URL('../node_modules/.cache/openapi/v1.json', import.meta.url));

// A spec left by an earlier run must not hide an export that wrote nothing.
rmSync(spec, { force: true });

const { error, status } = spawnSync(
	'dotnet',
	[
		'test',
		project,
		// A running AppHost locks the Debug output on Windows.
		'--configuration',
		'Release',
		'--filter',
		'FullyQualifiedName~OpenApiDocumentExportTests',
		'--nologo'
	],
	{ stdio: 'inherit', env: { ...process.env, OPENAPI_EXPORT_PATH: spec } }
);

if (error) {
	console.error(`OpenAPI export could not start dotnet: ${error.message}`);
	process.exit(1);
}
if (status !== 0) {
	console.error('OpenAPI export failed: fix the backend build or test host error above.');
	process.exit(1);
}
if (!existsSync(spec)) {
	console.error('OpenAPI export wrote no document: OpenApiDocumentExportTests did not run.');
	process.exit(1);
}
