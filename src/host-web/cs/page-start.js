import { dotnet } from './_framework/dotnet.js';

// Runs Program.Main, which lasts as long as the project does (HostWeb.Start), so it fails with whatever stopped the project. runMain, not dotnet.run, which exits the runtime when Main returns.
const { runMain } = await dotnet.create();
runMain().catch(error => console.error('the project failed:', error));
