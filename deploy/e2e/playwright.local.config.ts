// The same specs without Docker: a gateway started with dotnet, `vite preview` and a TCP proxy that blocks it. This
// checks the application, NOT the Compose stack, its images or its web server.
import { defineConfig } from '@playwright/test';
import composeConfig from './playwright.config';

process.env.MOAV_E2E_STACK = 'local';

export default defineConfig(composeConfig, { outputDir: '../../test-results/deploy-local' });
