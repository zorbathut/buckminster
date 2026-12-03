// Node entry point: boot the runtime, run C# Main, exit with its code. Run from the publish output's wwwroot, where _framework/ sits beside it.
import { dotnet } from './_framework/dotnet.js'

const { runMainAndExit } = await dotnet.create();

await runMainAndExit();
