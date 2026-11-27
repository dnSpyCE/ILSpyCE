// Copyright (c) 2011 AlphaSierraPapa for the SharpDevelop Team
//
// Permission is hereby granted, free of charge, to any person obtaining a copy of this
// software and associated documentation files (the "Software"), to deal in the Software
// without restriction, including without limitation the rights to use, copy, modify, merge,
// publish, distribute, sublicense, and/or sell copies of the Software, and to permit persons
// to whom the Software is furnished to do so, subject to the following conditions:
//
// The above copyright notice and this permission notice shall be included in all copies or
// substantial portions of the Software.
//
// THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR IMPLIED,
// INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY, FITNESS FOR A PARTICULAR
// PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE AUTHORS OR COPYRIGHT HOLDERS BE LIABLE
// FOR ANY CLAIM, DAMAGES OR OTHER LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR
// OTHERWISE, ARISING FROM, OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER
// DEALINGS IN THE SOFTWARE.

using System.Linq;
using ICSharpCode.NRefactory.CSharp;

namespace ICSharpCode.Decompiler.Ast.Transforms {
	/// <summary>
	/// Experimental, conservative code refactorings applied after the normal transform pipeline.
	/// The rules are adapted from the upstream ILSpy pipeline:
	/// - redundant <c>return;</c> removal (ILSpy's <c>RemoveRedundantReturn</c>),
	/// - if/else branch cleanup (ILSpy's <c>ConditionDetection</c>/<c>ReduceNestingTransform</c>),
	/// - dead store removal (ILSpy's <c>RemoveDeadStores</c>/<c>RemoveDeadVariableInit</c>).
	/// Only syntax-level, provably semantics-preserving rewrites are performed, since this
	/// decompiler branch has no type/symbol information.
	/// </summary>
	sealed class AutoRefactorTransform : IAstTransformPoolObject {
		DecompilerContext context;

		public void Reset(DecompilerContext context) {
			this.context = context;
		}

		public void Run(AstNode compilationUnit) {
			if (context == null || !context.Settings.AutoRefactorCode)
				return;
			if (compilationUnit == null || compilationUnit.IsNull)
				return;
			SimplifyIfElseStatements(compilationUnit);
			RemoveRedundantReturns(compilationUnit);
			RemoveDeadStores(compilationUnit);
			RemoveTrailingDeadStores(compilationUnit);
		}

		#region if/else cleanup
		static void SimplifyIfElseStatements(AstNode root) {
			foreach (var ifElse in root.Descendants.OfType<IfElseStatement>().ToList()) {
				if (ifElse.IsNull || ifElse.Parent == null)
					continue;

				var falseStatement = ifElse.FalseStatement;
				// if (c) { body } else { }  =>  if (c) { body }
				if (!falseStatement.IsNull && IsEmptyBlock(falseStatement)) {
					falseStatement.Remove();
					continue;
				}

				// if (!c) A else B  =>  if (c) B else A
				if (!falseStatement.IsNull && ifElse.Condition is UnaryOperatorExpression unary && unary.Operator == UnaryOperatorType.Not) {
					var innerCondition = unary.Expression;
					if (!innerCondition.IsNull) {
						SwapBranches(ifElse, unary, innerCondition, falseStatement);
						continue;
					}
				}

				// if (c) { } else { body }  =>  if (!c) { body }
				if (falseStatement.IsNull || !IsEmptyBlock(ifElse.TrueStatement))
					continue;
				InvertEmptyThenBranch(ifElse, falseStatement);
			}
		}

		static void SwapBranches(IfElseStatement ifElse, UnaryOperatorExpression negation, Expression innerCondition, Statement falseStatement) {
			var trueStatement = ifElse.TrueStatement;
			innerCondition.Remove();
			negation.Remove();
			trueStatement.Remove();
			falseStatement.Remove();
			ifElse.Condition = innerCondition;
			ifElse.TrueStatement = falseStatement;
			ifElse.FalseStatement = trueStatement;
		}

		static void InvertEmptyThenBranch(IfElseStatement ifElse, Statement body) {
			var condition = ifElse.Condition;
			condition.Remove();
			body.Remove();
			ifElse.Condition = InvertCondition(condition);
			ifElse.TrueStatement = body;
		}

		static bool IsEmptyBlock(Statement statement) {
			if (statement is EmptyStatement)
				return true;
			return statement is BlockStatement block && block.Statements.Count == 0;
		}

		static Expression InvertCondition(Expression condition) {
			if (condition is BinaryOperatorExpression binaryOp) {
				switch (binaryOp.Operator) {
				case BinaryOperatorType.Equality:
					binaryOp.Operator = BinaryOperatorType.InEquality;
					return binaryOp;
				case BinaryOperatorType.InEquality:
					binaryOp.Operator = BinaryOperatorType.Equality;
					return binaryOp;
				case BinaryOperatorType.GreaterThan:
					binaryOp.Operator = BinaryOperatorType.LessThanOrEqual;
					return binaryOp;
				case BinaryOperatorType.GreaterThanOrEqual:
					binaryOp.Operator = BinaryOperatorType.LessThan;
					return binaryOp;
				case BinaryOperatorType.LessThan:
					binaryOp.Operator = BinaryOperatorType.GreaterThanOrEqual;
					return binaryOp;
				case BinaryOperatorType.LessThanOrEqual:
					binaryOp.Operator = BinaryOperatorType.GreaterThan;
					return binaryOp;
				case BinaryOperatorType.ConditionalAnd:
					binaryOp.Operator = BinaryOperatorType.ConditionalOr;
					NegateOperands(binaryOp);
					return binaryOp;
				case BinaryOperatorType.ConditionalOr:
					binaryOp.Operator = BinaryOperatorType.ConditionalAnd;
					NegateOperands(binaryOp);
					return binaryOp;
				default:
					return new UnaryOperatorExpression(UnaryOperatorType.Not, condition);
				}
			}
			return new UnaryOperatorExpression(UnaryOperatorType.Not, condition);
		}

		static void NegateOperands(BinaryOperatorExpression binaryOp) {
			var left = binaryOp.Left;
			var right = binaryOp.Right;
			left.Remove();
			right.Remove();
			binaryOp.Left = new UnaryOperatorExpression(UnaryOperatorType.Not, left);
			binaryOp.Right = new UnaryOperatorExpression(UnaryOperatorType.Not, right);
		}
		#endregion

		#region redundant return removal
		static void RemoveRedundantReturns(AstNode root) {
			foreach (var method in root.Descendants.OfType<MethodDeclaration>()) {
				if (!(method.ReturnType is PrimitiveType primitiveType) || primitiveType.Keyword != "void")
					continue;
				RemoveTrailingReturn(method.Body);
			}
		}

		/// <summary>
		/// Removes an implicit <c>return;</c> at the end of a tail position. Only block statements
		/// and if/else branches are followed, so a <c>return;</c> inside a loop body is never touched.
		/// </summary>
		static void RemoveTrailingReturn(Statement statement) {
			if (statement.IsNull)
				return;
			if (statement is BlockStatement block) {
				if (block.Statements.Count == 0)
					return;
				var last = block.Statements.Last();
				if (last is ReturnStatement returnStatement && returnStatement.Expression.IsNull) {
					returnStatement.Remove();
					return;
				}
				RemoveTrailingReturn(last);
				return;
			}
			if (statement is IfElseStatement ifElse) {
				RemoveTrailingReturn(ifElse.TrueStatement);
				RemoveTrailingReturn(ifElse.FalseStatement);
			}
		}
		#endregion

		#region dead stores
		static void RemoveDeadStores(AstNode root) {
			foreach (var block in root.Descendants.OfType<BlockStatement>()) {
				var statements = block.Statements.ToList();
				for (int i = statements.Count - 1; i > 0; i--) {
					if (statements[i].Parent == null)
						continue;
					if (IsDeadStore(statements[i - 1], statements[i]))
						statements[i].Remove();
				}
			}
		}

		/// <summary>
		/// Returns true if <paramref name="second"/> immediately overwrites the value written by
		/// <paramref name="first"/> without any read in between.
		/// </summary>
		static bool IsDeadStore(Statement first, Statement second) {
			var firstAssignment = (first as ExpressionStatement)?.Expression as AssignmentExpression;
			var secondAssignment = (second as ExpressionStatement)?.Expression as AssignmentExpression;
			if (firstAssignment == null || secondAssignment == null)
				return false;
			if (firstAssignment.Operator != AssignmentOperatorType.Assign || secondAssignment.Operator != AssignmentOperatorType.Assign)
				return false;
			if (!IsSideEffectFree(firstAssignment.Right) || !IsSideEffectFree(secondAssignment.Right))
				return false;
			return firstAssignment.Left.ToString() == secondAssignment.Left.ToString()
				&& firstAssignment.Right.ToString() == secondAssignment.Right.ToString();
		}

		static bool IsSideEffectFree(Expression expression) {
			return expression is PrimitiveExpression
				|| expression is NullReferenceExpression
				|| expression is ThisReferenceExpression
				|| expression is IdentifierExpression
				|| expression is DefaultValueExpression;
		}

		/// <summary>
		/// Removes a trailing assignment to a local declared in the same block, e.g. the
		/// <c>task = null;</c> that upstream ILSpy's dead store elimination removes.
		/// </summary>
		static void RemoveTrailingDeadStores(AstNode root) {
			foreach (var block in root.Descendants.OfType<BlockStatement>().ToList()) {
				if (block.Statements.Count == 0)
					continue;
				var last = block.Statements.Last();
				var assignment = (last as ExpressionStatement)?.Expression as AssignmentExpression;
				if (assignment == null || assignment.Operator != AssignmentOperatorType.Assign)
					continue;
				if (!(assignment.Left is IdentifierExpression target) || target.TypeArguments.Count != 0)
					continue;
				if (!IsSideEffectFree(assignment.Right))
					continue;
				string name = target.Identifier;
				if (!IsDeclaredInBlock(block, name) || IsCapturedByNestedFunction(block, name))
					continue;
				last.Remove();
			}
		}

		static bool IsDeclaredInBlock(BlockStatement block, string name) {
			foreach (var statement in block.Statements) {
				if (!(statement is VariableDeclarationStatement declaration))
					continue;
				foreach (var variable in declaration.Variables) {
					if (variable.Name == name)
						return true;
				}
			}
			return false;
		}

		static bool IsCapturedByNestedFunction(BlockStatement block, string name) {
			foreach (var node in block.Descendants) {
				if (!(node is AnonymousMethodExpression) && !(node is LambdaExpression))
					continue;
				foreach (var identifier in node.Descendants.OfType<IdentifierExpression>()) {
					if (identifier.Identifier == name)
						return true;
				}
			}
			return false;
		}
		#endregion
	}
}
