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
using ICSharpCode.Decompiler.ILAst;
using ICSharpCode.NRefactory.CSharp;

namespace ICSharpCode.Decompiler.Ast.Transforms {
	/// <summary>
	/// Removes the <c>local = null;</c> cleanup stores that obfuscators insert at the end of a
	/// local's lifetime. The store itself is dead (the variable is never read afterwards), but it
	/// breaks later transforms: <see cref="DeclareVariables"/> turns it into a second declaration
	/// of the same variable (CS0136) and <see cref="DelegateConstruction"/> refuses to inline a
	/// display class that is reset to <c>null</c> (CS0426).
	/// Upstream ILSpy removes these stores in its IL-level dead store elimination; this branch has
	/// no such pass, so the equivalent is done here on the syntax tree.
	/// </summary>
	sealed class RemoveDeadNullStores : IAstTransformPoolObject {
		public void Reset(DecompilerContext context) {
		}

		public void Run(AstNode node) {
			if (node is null || node.IsNull)
				return;
			foreach (var body in GetMethodBodies(node)) {
				RemoveDeadNullStoresFromBody(body);
			}
		}

		static List<BlockStatement> GetMethodBodies(AstNode root) {
			var bodies = new List<BlockStatement>();
			if (root is BlockStatement block) {
				bodies.Add(block);
				return bodies;
			}
			foreach (var node in root.Descendants) {
				BlockStatement body = null;
				if (node is MethodDeclaration methodDeclaration)
					body = methodDeclaration.Body;
				else if (node is ConstructorDeclaration constructorDeclaration)
					body = constructorDeclaration.Body;
				else if (node is OperatorDeclaration operatorDeclaration)
					body = operatorDeclaration.Body;
				else if (node is Accessor accessor)
					body = accessor.Body;
				if (body != null && !body.IsNull)
					bodies.Add(body);
			}
			return bodies;
		}

		static void RemoveDeadNullStoresFromBody(BlockStatement body) {
			var candidates = new List<ExpressionStatement>();
			foreach (var node in body.DescendantsAndSelf) {
				if (node is ExpressionStatement statement && GetAssignedVariable(statement) != null)
					candidates.Add(statement);
			}
			foreach (var statement in candidates) {
				// A previous removal can only remove outer statements, never nested ones
				if (statement.Parent is null)
					continue;
				ILVariable variable = GetAssignedVariable(statement);
				if (variable is null)
					continue;
				if (IsCapturedByNestedFunction(body, variable))
					continue;
				if (IsUsedAfter(statement, body, variable))
					continue;
				statement.Remove();
			}
		}

		/// <summary>
		/// Matches '<c>identifier = null;</c>' and returns the variable that is stored to.
		/// </summary>
		static ILVariable GetAssignedVariable(ExpressionStatement statement) {
			if (!(statement.Expression is AssignmentExpression assignment))
				return null;
			if (assignment.Operator != AssignmentOperatorType.Assign)
				return null;
			if (!(assignment.Left is IdentifierExpression identifier) || identifier.TypeArguments.Count != 0)
				return null;
			if (!(assignment.Right is NullReferenceExpression))
				return null;
			return identifier.Annotation<ILVariable>();
		}

		static bool IsUsedAfter(AstNode node, BlockStatement body, ILVariable variable) {
			for (AstNode current = node; current != null && current != body; current = current.Parent) {
				for (AstNode sibling = current.NextSibling; sibling != null; sibling = sibling.NextSibling) {
					if (UsesVariable(sibling, variable))
						return true;
				}
			}
			return false;
		}

		static bool UsesVariable(AstNode node, ILVariable variable) {
			foreach (var descendant in node.DescendantsAndSelf) {
				if (descendant is IdentifierExpression identifier && identifier.Annotation<ILVariable>() == variable)
					return true;
			}
			return false;
		}

		static bool IsCapturedByNestedFunction(BlockStatement body, ILVariable variable) {
			foreach (var node in body.Descendants) {
				if (!(node is LambdaExpression) && !(node is AnonymousMethodExpression))
					continue;
				if (UsesVariable(node, variable))
					return true;
			}
			return false;
		}
	}
}
