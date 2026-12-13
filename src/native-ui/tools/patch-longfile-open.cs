using System;
using System.IO;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

// Patch System.IO.LongFile.Open to build the FileStream from the PATH string
// instead of from a Win32 CreateFile handle.
//
// Mono's FileStream(SafeFileHandle) is unusable for shim-created handles: on
// Unix MonoIO.GetFileType looks the handle value up in Mono's internal
// MonoFDHandle table, and fds created behind Mono's back (libwin32compat
// CreateFileW -> open()) are not registered there, so every LongFile stream
// died in FileStream.Init with:
//     IOException: Invalid handle to path "[Unknown]"
// The string ctor (base(string, FileMode, ...)) goes through MonoIO.Open and
// is handled natively. NormalizeLongPath returns a clean POSIX path for short
// paths and a "\\?\"-prefixed one for >=260-char paths; strip that prefix so
// the runtime's open() sees a real path.

if (args.Length != 2)
{
    Console.Error.WriteLine("usage: patch-longfile-open <input-Colossal.IO.dll> <output.dll>");
    return 2;
}

var input = Path.GetFullPath(args[0]);
var output = Path.GetFullPath(args[1]);
var resolver = new DefaultAssemblyResolver();
resolver.AddSearchDirectory(Path.GetDirectoryName(input)!);
var assembly = AssemblyDefinition.ReadAssembly(input, new ReaderParameters
{
    ReadSymbols = false,
    ReadWrite = false,
    InMemory = true,
    AssemblyResolver = resolver,
});

var longFile = assembly.MainModule.GetType("System.IO.LongFile")!;
var method = longFile.Methods.Single(m =>
    m.Name == "Open" &&
    m.Parameters.Count == 7 &&
    m.Parameters[0].ParameterType.FullName == "System.String" &&
    m.Parameters[4].ParameterType.FullName == "System.Int32");

var module = assembly.MainModule;

var normalize = module.GetType("System.IO.LongPath")!
    .Methods.Single(m => m.Name == "NormalizeLongPath" && m.Parameters.Count == 1);

var streamCtor = longFile.NestedTypes.Single(t => t.Name == "FileStreamWithDisposeCallback")
    .Methods.Single(m => m.Name == ".ctor" &&
                         m.Parameters.Count == 8 &&
                         m.Parameters[0].ParameterType.FullName == "System.String");

// Build every new type/method reference against the assembly's own corlib
// (mscorlib). Hand-built TypeReference/MethodReference objects tripped Mono's
// metadata parser ("Expected reference type but got type kind 17"), so instead
// reuse references that already exist inside the assembly's IL.
var corlib = module.AssemblyReferences.First(r => r.Name == "mscorlib");

// find an existing Call/Callvirt operand of the wanted shape anywhere in the module
MethodReference FindRef(string name, int paramCount, string declaringName)
{
    foreach (var t in module.GetTypes())
    {
        foreach (var m in t.Methods)
        {
            if (m.Body == null) continue;
            foreach (var i in m.Body.Instructions)
            {
                if ((i.OpCode == OpCodes.Call || i.OpCode == OpCodes.Callvirt) &&
                    i.Operand is MethodReference mr &&
                    mr.Name == name &&
                    mr.Parameters.Count == paramCount &&
                    mr.DeclaringType.FullName == declaringName)
                {
                    return mr;
                }
            }
        }
    }
    throw new InvalidOperationException($"no existing reference for {declaringName}::{name}/{paramCount}");
}

var startsWith = FindRef("StartsWith", 1, "System.String");
var substring = FindRef("Substring", 1, "System.String");
var newGuid = FindRef("NewGuid", 0, "System.Guid");

// Guid must carry IsValueType=true (Cecil writes "valuetype"/"class" in the
// local signature from this flag; a hand-built ref defaults to class, and Mono
// rejects a class-marked System.Guid with "Expected reference type but got
// type kind 17"). The original Open body already declares a Guid local -- reuse
// that TypeReference verbatim. String/bool come from the module's own TypeSystem.
var guidRef = method.Body.Variables
    .First(v => v.VariableType.FullName == "System.Guid").VariableType;
var stringType = module.TypeSystem.String;
var sysBool = module.TypeSystem.Boolean;

var bufferSize = method.Parameters[4];
var options = method.Parameters[5];
var disposeCallback = method.Parameters[6];

var body = new MethodBody(method);
body.InitLocals = true;
body.MaxStackSize = 8;
var textVar = new VariableDefinition(stringType);
var guidVar = new VariableDefinition(guidRef);
var isAsyncVar = new VariableDefinition(sysBool);
body.Variables.Add(textVar);
body.Variables.Add(guidVar);
body.Variables.Add(isAsyncVar);

var il = body.GetILProcessor();

// string text = LongPath.NormalizeLongPath(path);
il.Emit(OpCodes.Ldarg_0);
il.Emit(OpCodes.Call, normalize);
il.Emit(OpCodes.Stloc, textVar);

// if (text.StartsWith("\\\\?\\")) text = text.Substring(4);
var skipStrip = Instruction.Create(OpCodes.Nop);
il.Emit(OpCodes.Ldloc, textVar);
il.Emit(OpCodes.Ldstr, "\\\\?\\");
il.Emit(OpCodes.Callvirt, startsWith);
il.Emit(OpCodes.Brfalse, skipStrip);
il.Emit(OpCodes.Ldloc, textVar);
il.Emit(OpCodes.Ldc_I4_4);
il.Emit(OpCodes.Callvirt, substring);
il.Emit(OpCodes.Stloc, textVar);
il.Append(skipStrip);

// Guid guid = Guid.NewGuid();
il.Emit(OpCodes.Call, newGuid);
il.Emit(OpCodes.Stloc, guidVar);

// if (bufferSize == 0) bufferSize = 4096;
var skipBuf = Instruction.Create(OpCodes.Nop);
il.Emit(OpCodes.Ldarg, bufferSize);
il.Emit(OpCodes.Brtrue, skipBuf);
il.Emit(OpCodes.Ldc_I4, 4096);
il.Emit(OpCodes.Starg, bufferSize);
il.Append(skipBuf);

// bool isAsync = (options & FileOptions.Asynchronous) == FileOptions.Asynchronous;
il.Emit(OpCodes.Ldarg, options);
il.Emit(OpCodes.Ldc_I4, 0x40000000);
il.Emit(OpCodes.And);
il.Emit(OpCodes.Ldc_I4, 0x40000000);
il.Emit(OpCodes.Ceq);
il.Emit(OpCodes.Stloc, isAsyncVar);

// return new FileStreamWithDisposeCallback(text, guid, mode, access, share, bufferSize, isAsync, disposeCallback);
il.Emit(OpCodes.Ldloc, textVar);
il.Emit(OpCodes.Ldloc, guidVar);
il.Emit(OpCodes.Ldarg_1);
il.Emit(OpCodes.Ldarg_2);
il.Emit(OpCodes.Ldarg_3);
il.Emit(OpCodes.Ldarg, bufferSize);
il.Emit(OpCodes.Ldloc, isAsyncVar);
il.Emit(OpCodes.Ldarg, disposeCallback);
il.Emit(OpCodes.Newobj, streamCtor);
il.Emit(OpCodes.Ret);

method.Body = body;

Directory.CreateDirectory(Path.GetDirectoryName(output)!);
assembly.Write(output, new WriterParameters { WriteSymbols = false });
Console.WriteLine($"patched LongFile.Open to string-based FileStream: {output}");
return 0;