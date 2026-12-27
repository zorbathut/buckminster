import { dotnet } from './_framework/dotnet.js';

// Runs Program.Main, which starts the project and returns; animation frames drive it from then on. runMain, not dotnet.run, which exits the runtime when Main returns. Not awaited: on a threaded build it waits for every foreground thread, so a failure is reported instead.
const { runMain } = await dotnet.create();
runMain().catch(error => console.error('the project failed to start:', error));
