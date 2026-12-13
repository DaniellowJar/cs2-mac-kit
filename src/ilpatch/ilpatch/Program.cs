// ilpatch <dll> <op> ...   ops:
//   callfalse=Type::Method   replace calls to a parameterless static bool with false
//   dropcall=TypeNameContains::Callee   remove calls made from matching types
//   noop=Type::Method        empty a void method
//   nulltask=Type::Method    wrap an early "return null" in Task.FromResult
//   false=Type::Method | true=Type::Method   make a bool method return a constant
using System; using System.IO; using System.Linq; using Mono.Cecil; using Mono.Cecil.Cil;
var path = args[0];
var resolver = new DefaultAssemblyResolver(); resolver.AddSearchDirectory(Path.GetDirectoryName(Path.GetFullPath(path)));
var asm = AssemblyDefinition.ReadAssembly(new MemoryStream(File.ReadAllBytes(path)), new ReaderParameters { AssemblyResolver = resolver });
var types = asm.MainModule.GetTypes().ToList();
foreach (var op in args.Skip(1)) {
    var kv = op.Split('=', 2); var tm = kv[1].Split("::"); int n = 0;
    if (kv[0] == "dropcall") {   // dropcall=TypeNameContains::Callee  (static void, no parameters)
        foreach (var m in types.Where(t => t.FullName.Contains(tm[0])).SelectMany(t => t.Methods).Where(m => m.HasBody))
            foreach (var i in m.Body.Instructions)
                if (i.OpCode == OpCodes.Call && i.Operand is MethodReference r && r.Name == tm[1] && !r.HasParameters && r.ReturnType.FullName == "System.Void")
                { i.OpCode = OpCodes.Nop; i.Operand = null; n++; }
    } else if (kv[0] == "callfalse") {
        foreach (var m in types.SelectMany(t => t.Methods).Where(m => m.HasBody))
            foreach (var i in m.Body.Instructions)
                if (i.Operand is MethodReference r && r.Name == tm[1] && r.DeclaringType.FullName == tm[0] && r.ReturnType.FullName == "System.Boolean" && !r.HasParameters)
                { i.OpCode = OpCodes.Ldc_I4_0; i.Operand = null; n++; }
    } else if (kv[0] == "nulltask") {   // "return null" from a Task-returning method -> a completed Task with null
        foreach (var m in types.Where(t => t.FullName == tm[0]).SelectMany(t => t.Methods).Where(m => m.Name == tm[1] && m.HasBody)) {
            var wrap = m.Body.Instructions.Select(i => i.Operand as MethodReference).First(r => r != null && r.Name == "FromResult");
            var il = m.Body.GetILProcessor();
            foreach (var i in m.Body.Instructions.Where(i => i.OpCode == OpCodes.Ldnull && i.Next.OpCode.Name.StartsWith("stloc") && i.Next.Next.OpCode.Name.StartsWith("leave")).ToList())
            { il.InsertAfter(i, il.Create(OpCodes.Call, wrap)); n++; }
        }
    } else {
        foreach (var m in types.Where(t => t.FullName == tm[0]).SelectMany(t => t.Methods).Where(m => m.Name == tm[1] && m.HasBody)) {
            m.Body.Instructions.Clear(); m.Body.ExceptionHandlers.Clear(); m.Body.Variables.Clear();
            var il = m.Body.GetILProcessor();
            if (kv[0] == "true") il.Emit(OpCodes.Ldc_I4_1); else if (kv[0] == "false") il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Ret); n++;
        }
    }
    Console.WriteLine($"{Path.GetFileName(path)} {op}: {n}");
}
asm.Write(path);
