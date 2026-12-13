using System; using System.IO; using System.Linq; using Mono.Cecil; using Mono.Cecil.Cil;
// TerrainSystem.RenderCascade binds the cascade slice with colorLoadAction = DontCare when the whole cascade is redrawn
// (RenderBufferLoadAction.DontCare = 2). DrawHeightAdjustments re-binds the same RenderTargetBinding after its CopyTexture,
// so on Apple-silicon Metal (tile-based GPU) every tile touched by the later lot/lane/area draws starts undefined (0):
// stair-stepped terrain along roads, water walls. Always load (RenderBufferLoadAction.Load = 0).
// usage: <in Game.dll> <out Game.dll|->
var input = Path.GetFullPath(args[0]);
var resolver = new DefaultAssemblyResolver(); resolver.AddSearchDirectory(Path.GetDirectoryName(input)!); if (Environment.GetEnvironmentVariable("MANAGED") is string md) resolver.AddSearchDirectory(md);
var asm = AssemblyDefinition.ReadAssembly(input, new ReaderParameters { InMemory = true, AssemblyResolver = resolver });
var t = asm.MainModule.Types.First(x => x.FullName == "Game.Simulation.TerrainSystem");
var m = t.Methods.First(x => x.Name == "RenderCascade");
var ins = m.Body.Instructions;
var ctor = ins.First(i => i.OpCode == OpCodes.Newobj && i.Operand is MethodReference r && r.DeclaringType.Name == "RenderTargetBinding" || (i.OpCode == OpCodes.Call && i.Operand is MethodReference r2 && r2.DeclaringType.Name == "RenderTargetBinding" && r2.Name == ".ctor"));
int ci = ins.IndexOf(ctor);
for (int k = Math.Max(0, ci - 40); k <= ci; k++) Console.WriteLine($"  {(k == ci ? ">" : " ")} {ins[k]}");
var dontCare = ins.Take(ci).Where(i => i.OpCode == OpCodes.Ldc_I4_2).ToList();
Console.WriteLine("ldc.i4.2 before ctor: " + dontCare.Count);
if (args[1] == "-") return;
// the colour load action is the conditional (num && flag) ? DontCare : Load computed first; replace every DontCare constant before the ctor
var colour = dontCare.First(i => i.Next.OpCode.Code == Code.Stloc_2 || i.Next.OpCode.Code == Code.Stloc_S || i.Next.OpCode.Code == Code.Stloc); colour.OpCode = OpCodes.Ldc_I4_0; colour.Operand = null; dontCare = new System.Collections.Generic.List<Instruction> { colour };
asm.Write(Path.GetFullPath(args[1]));
Console.WriteLine("patched " + dontCare.Count);
