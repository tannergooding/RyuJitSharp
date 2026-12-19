using static RyuJitSharp.GenTreeFlags;
using static RyuJitSharp.genTreeOps;

namespace RyuJitSharp;

public partial class Compiler
{
    private void optAssertionPropUpdateNonFaultingStmt(BasicBlock block, Statement statement)
    {
        if (optAssertionPropagatedCurrentStmt || !optAssertionPropNonFaultingCurrentStmt)
        {
            return;
        }

        gtUpdateStmtSideEffects(statement);
        if (fgCheckRemoveStmt(block, statement))
        {
            return;
        }

        foreach (var node in statement.TreeList)
        {
            GenTree? op1 = null;
            if ((node.Oper is GT_COMMA) ||
                ((node.Oper is GT_LT or GT_LE or GT_GE or GT_GT) && node.AsOp().Op2.Oper.IsIntegralConst))
            {
                op1 = node.AsOp().Op1;
            }

            if ((op1 is not null) && op1.Oper.IsIndirOrArrMetaData && ((op1.Flags & GTF_SIDE_EFFECT) == 0))
            {
                optAssertionPropagatedCurrentStmt = true;
                break;
            }
        }
    }
}
