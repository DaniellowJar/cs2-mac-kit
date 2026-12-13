using System;
using System.IO;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

// R6/R7 scaffolding: IOUtils.GetStorageStatus uses Windows drive-letter logic (Path.GetPathRoot(p).Remove(1)) and throws on macOS ("/").
// Replace its body: total = available = 1 TiB. usage: <in.dll> <out.dll>
var input = Path.GetFullPath(args[0]); var output = Path.GetFullPath(args[1]);
var resolver = new DefaultAssemblyResolver(); resolver.AddSearchDirectory(Path.GetDirectoryName(input)!);
var asm = AssemblyDefinition.ReadAssembly(input, new ReaderParameters { InMemory = true, AssemblyResolver = resolver });
var type = asm.MainModule.Types.SelectMany(t => new[] { t }.Concat(t.NestedTypes)).First(t => t.FullName == "Colossal.IO.IOUtils");
var m = type.Methods.First(x => x.Name == "GetStorageStatus");
var body = new MethodBody(m) { InitLocals = false }; var il = body.GetILProcessor();
il.Append(Instruction.Create(OpCodes.Ldarg_1)); il.Append(Instruction.Create(OpCodes.Ldc_I8, 1099511627776L)); il.Append(Instruction.Create(OpCodes.Stind_I8));
il.Append(Instruction.Create(OpCodes.Ldarg_2)); il.Append(Instruction.Create(OpCodes.Ldc_I8, 1099511627776L)); il.Append(Instruction.Create(OpCodes.Stind_I8));
il.Append(Instruction.Create(OpCodes.Ret)); m.Body = body;
asm.Write(output);
Console.WriteLine("patched " + m.FullName);
