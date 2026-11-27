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

using System.Collections.Generic;
using System.Linq;
using dnlib.DotNet;
using dnSpy.Contracts.Text;
using ICSharpCode.NRefactory.CSharp;

namespace ICSharpCode.Decompiler.Ast.Transforms {
	/// <summary>
	/// Repairs the remains of an <c>await</c> that the async decompiler failed to fold:
	/// <code>
	/// TaskAwaiter&lt;object&gt; taskAwaiter = SomethingAsync().GetAwaiter();
	/// if (!taskAwaiter.IsCompleted) {
	///     await taskAwaiter;          // CS1061: TaskAwaiter has no GetAwaiter()
	///     TaskAwaiter&lt;object&gt; taskAwaiter2;
	///     taskAwaiter = taskAwaiter2; // CS0165
	/// }
	/// ... taskAwaiter.GetResult() ...
	/// </code>
	/// is rewritten to <c>var taskAwaiter = await SomethingAsync();</c> and the
	/// <c>GetResult()</c> calls are replaced with the variable.
	/// </summary>
	sealed class RepairBrokenAwaits : IAstTransformPoolObject {
		public void Reset(DecompilerContext context) {
		}

		public void Run(AstNode node) {
			if (node is null || node.IsNull)
				return;
			foreach (var block in node.DescendantsAndSelf.OfType<BlockStatement>().ToList()) {
				bool changed = true;
				while (changed) {
					changed = false;
					var statements = block.Statements.ToList();
					for (int i = 0; i + 1 < statements.Count; i++) {
						if (TryRepair(statements, i)) {
							changed = true;
							break;
						}
					}
				}
			}
		}

		static bool TryRepair(List<Statement> statements, int index) {
			if (!(statements[index] is VariableDeclarationStatement declaration) || declaration.Variables.Count != 1)
				return false;
			VariableInitializer initializer = declaration.Variables.Single();
			if (!(initializer.Initializer is InvocationExpression getAwaiter))
				return false;
			if (!(getAwaiter.Target is MemberReferenceExpression getAwaiterRef) || getAwaiterRef.MemberName != "GetAwaiter")
				return false;
			if (getAwaiter.Arguments.Count != 0 || getAwaiterRef.Target.IsNull)
				return false;
			string name = initializer.Name;
			if (string.IsNullOrEmpty(name))
				return false;

			if (!(statements[index + 1] is IfElseStatement ifStatement) || !ifStatement.FalseStatement.IsNull)
				return false;
			if (!(ifStatement.Condition is UnaryOperatorExpression notExpr) || notExpr.Operator != UnaryOperatorType.Not)
				return false;
			if (!(notExpr.Expression is MemberReferenceExpression isCompleted) || isCompleted.MemberName != "IsCompleted")
				return false;
			if (!(isCompleted.Target is IdentifierExpression isCompletedTarget) || isCompletedTarget.Identifier != name)
				return false;
			if (!(ifStatement.TrueStatement is BlockStatement ifBody))
				return false;

			bool hasAwait = false;
			foreach (var statement in ifBody.Statements) {
				if (statement is ExpressionStatement awaitStatement && awaitStatement.Expression is UnaryOperatorExpression awaitExpr &&
					awaitExpr.Operator == UnaryOperatorType.Await &&
					awaitExpr.Expression is IdentifierExpression awaitedIdentifier && awaitedIdentifier.Identifier == name) {
					hasAwait = true;
					continue;
				}
				// The rest of the block is leftover state machine bookkeeping, e.g. 'TaskAwaiter<T> tmp; awaiter = tmp;'
				if (statement is VariableDeclarationStatement)
					continue;
				if (statement is ExpressionStatement assignmentStatement &&
					assignmentStatement.Expression is AssignmentExpression assignment &&
					assignment.Operator == AssignmentOperatorType.Assign &&
					assignment.Left is IdentifierExpression assignmentTarget && assignmentTarget.Identifier == name)
					continue;
				return false;
			}
			if (!hasAwait)
				return false;

			// Every later use of the awaiter has to be 'awaiter.GetResult()', otherwise the rewrite isn't safe
			var getResultCalls = new List<InvocationExpression>();
			for (int i = index + 2; i < statements.Count; i++) {
				foreach (var descendant in statements[i].DescendantsAndSelf) {
					if (!(descendant is IdentifierExpression identifier) || identifier.Identifier != name)
						continue;
					if (!(identifier.Parent is MemberReferenceExpression memberRef) || memberRef.MemberName != "GetResult")
						return false;
					if (!(memberRef.Parent is InvocationExpression invocation) || invocation.Target != memberRef ||
						invocation.Arguments.Count != 0)
						return false;
					getResultCalls.Add(invocation);
				}
			}
			if (getResultCalls.Count == 0)
				return false;
			if (!ReturnsValue(getResultCalls[0]))
				return false;

			Expression awaited = getAwaiterRef.Target.Detach();
			var resultInitializer = new VariableInitializer(BoxedTextColor.Local, name,
				new UnaryOperatorExpression(UnaryOperatorType.Await, awaited));
			declaration.ReplaceWith(new VariableDeclarationStatement {
				Type = new SimpleType("var").WithAnnotation(BoxedTextColor.Keyword),
				Variables = { resultInitializer }
			});
			ifStatement.Remove();
			foreach (var call in getResultCalls)
				call.ReplaceWith(new IdentifierExpression(name));
			return true;
		}

		static bool ReturnsValue(InvocationExpression getResultCall) {
			IMethod method = getResultCall.Annotation<IMethod>();
			if (method is null || method.MethodSig is null || method.MethodSig.RetType is null)
				return true; // nothing is known about it; the GetResult() call itself implies a value
			return method.MethodSig.RetType.ElementType != ElementType.Void;
		}
	}
}
