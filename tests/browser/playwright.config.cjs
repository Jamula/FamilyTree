const { defineConfig, devices } = require('@playwright/test');
const path = require('node:path');

const webProject = path.join('src', 'FamilyTree.Web', 'FamilyTree.Web.csproj');

module.exports = defineConfig({
  testDir: '.',
  testMatch: '**/*.spec.cjs',
  fullyParallel: false,
  workers: 1,
  reporter: 'list',
  use: {
    baseURL: 'http://127.0.0.1:5187',
    trace: 'off',
    screenshot: 'off',
    video: 'off',
  },
  projects: [
    { name: 'desktop-chromium', use: { ...devices['Desktop Chrome'] } },
    { name: 'mobile-chromium', use: { ...devices['Pixel 5'] } },
  ],
  webServer: {
    command: `dotnet run --project "${webProject}" --configuration Release --no-launch-profile --urls http://127.0.0.1:5187`,
    cwd: path.resolve(__dirname, '../..'),
    url: 'http://127.0.0.1:5187/health',
    reuseExistingServer: false,
    timeout: 120000,
    env: { FAMILYTREE_PRIVATE_MODE: 'false', FAMILYTREE_OTLP_ENABLED: 'false' },
  },
});
