using System; using System.IO; using System.Linq; using Mono.Cecil; using Mono.Cecil.Cil;
// TaskManager.<.ctor>b__28_0 asserts taskGroups.ContainsKey(info.group), but Prune() may already have removed the
// group key when a later task in that group reports (a race; native arm64 hits it at SimulationSystem.OnGamePreload).
// Replace the assert with on-demand registration: if (!ok) ScheduleGroup(info.group, 1). usage: <in.dll> <out.dll|->
var input = Path.GetFullPath(args[0]);
var resolver = new DefaultAssemblyResolver(); resolver.AddSearchDirectory(Path.GetDirectoryName(input)!);
var asm = AssemblyDefinition.ReadAssembly(input, new ReaderParameters { InMemory = true, AssemblyResolver = resolver });
var tm = asm.MainModule.Types.First(t => t.FullName == "Colossal.TaskManager");
var m = tm.Methods.First(x => x.Name == "<.ctor>b__28_0");
var sched = tm.Methods.First(x => x.Name == "ScheduleGroup");
var assert = m.Body.Instructions.Single(i => i.OpCode == OpCodes.Call && i.Operand is MethodReference r && r.Name == "IsTrue");
var getGroup = (MethodReference)m.Body.Instructions.First(i => i.Operand is MethodReference r && r.Name == "get_group").Operand;
if (args[1] == "-") { foreach (var i in m.Body.Instructions) Console.WriteLine("  " + i); return; }
var il = m.Body.GetILProcessor();
var next = assert.Next;
il.Replace(assert, il.Create(OpCodes.Brtrue_S, next));
var at = next;
foreach (var ins in new[] { il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldarga_S, m.Parameters[0]), il.Create(OpCodes.Call, getGroup),
                            il.Create(OpCodes.Ldc_I4_1), il.Create(OpCodes.Call, sched) })
  il.InsertBefore(at, ins);
// brtrue must jump past the inserted block to the original next instruction
m.Body.Instructions.First(i => i.OpCode == OpCodes.Brtrue_S && i.Operand == next).Operand = next;
asm.Write(Path.GetFullPath(args[1]));
foreach (var i in m.Body.Instructions.Take(16)) Console.WriteLine("  " + i);
