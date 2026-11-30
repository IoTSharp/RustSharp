using RustSharp.Semantics;
using N = RustSharp.Semantics.SafeCoreHirNodeKind;

namespace RustSharp.CodeGen.IL;

public static partial class SafeCoreGenericClrLowering
{
    private sealed partial class Lowerer
    {
        private readonly Dictionary<string, FunctionTarget> functionValues = new(StringComparer.Ordinal);

        private sealed record FunctionTarget(int Id, Method Method);

        private void IndexFunctionValues(SafeCoreGenericAnalysisProgram program)
        {
            var keys = new SortedSet<string>(StringComparer.Ordinal);
            foreach (SafeCoreGenericSpecialization specialization in program.Specializations)
            {
                foreach ((int nodeId, GenericFunctionInstance instance) in specialization.Calls)
                {
                    SafeCoreHirNode node = Hir.GetNode(nodeId);
                    Step(node);
                    if (node.Kind == N.NameExpression) keys.Add(InstanceKey(instance, node));
                }
            }

            // The closed instance limit also bounds the number of callable IDs.
            foreach (string key in keys)
            {
                if (!methods.TryGetValue(key, out Method? target) ||
                    target.Specialization.PlannedSignature.ParameterTypes.Length != 1)
                    Fail(program.Hir.Root!, "A function value requires a reachable closed method with one parameter.");
                Step(target!.Specialization.Declaration);
                functionValues.Add(key, new(functionValues.Count + 1, target));
            }
        }

        private sealed partial class BodyLowerer
        {
            private void LoadFunctionValue(SafeCoreHirNode node)
            {
                if (!method.Specialization.Calls.TryGetValue(node.Id, out GenericFunctionInstance? instance) ||
                    !owner.functionValues.TryGetValue(owner.InstanceKey(instance, node), out FunctionTarget? target))
                {
                    Fail(node, "A function value has no checked target.");
                    return;
                }
                Emit(new ClrLirLoadInt32(target.Id));
                Emit(new ClrLirConstructValue(owner.Layout(ValueType(node), node)));
            }

            private void CallFunctionValue(SafeCoreHirNode node, SafeCoreHirNode callee, RustType signature, int depth)
            {
                int function = Evaluate(callee, depth + 1);
                int argument = Evaluate(Child(node, 1), depth + 1);
                if (current is null) return;

                ClrLirValueType layout = owner.Layout(signature, callee);
                Block join = NewBlock();
                bool hasTarget = false;
                foreach (FunctionTarget target in owner.functionValues.Values.OrderBy(static target => target.Id))
                {
                    owner.Step(node, depth);
                    GenericMonomorphizedFunction methodSignature = target.Method.Specialization.PlannedSignature;
                    if (!methodSignature.ParameterTypes[0].Equals(signature.Arguments[0]) ||
                        !methodSignature.ReturnType.Equals(signature.Arguments[1])) continue;

                    Block invoke = NewBlock();
                    Block next = NewBlock();
                    Emit(new ClrLirLoadLocal(function));
                    Emit(new ClrLirReadField(layout, 0));
                    Emit(new ClrLirLoadInt32(target.Id));
                    Emit(new ClrLirBinary(ClrLirBinaryOperator.Equal, ClrLirType.I32));
                    Emit(new ClrLirBranchTrue(invoke.Label));
                    Terminate(new ClrLirBranch(next.Label));
                    Start(invoke);
                    Emit(new ClrLirLoadLocal(argument));
                    Emit(new ClrLirCall(new(target.Method.Name, ReturnType(target.Method), [owner.Map(signature.Arguments[0], node)])));
                    Terminate(new ClrLirBranch(join.Label));
                    Start(next);
                    hasTarget = true;
                }
                Terminate(new ClrLirThrowIndexOutOfRange());
                if (hasTarget) Start(join);
            }
        }
    }
}
