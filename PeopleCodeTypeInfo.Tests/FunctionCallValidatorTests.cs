using PeopleCodeTypeInfo.Contracts;
using PeopleCodeTypeInfo.Functions;
using PeopleCodeTypeInfo.Types;
using PeopleCodeTypeInfo.Validation;
using Xunit;

namespace PeopleCodeTypeInfo.Tests;

/// <summary>
/// Tests for FunctionCallValidator backtracking and complex parameter matching
/// </summary>
public class FunctionCallValidatorTests
{
    /// <summary>
    /// Tests the backtracking fix for nested VariableParameter inside ParameterGroup.
    ///
    /// Signature: GetPageField(page: string, scrollpath: ((recname: @Record, row_num: number){0-2}, target_rec: @Record)?, target_row: number?, fieldname: string) -> field
    ///
    /// Test case: string, @RECORD, number, string
    /// Expected: Valid - the {0-2} repetition should try 0 iterations, allowing target_rec to consume the @RECORD
    /// </summary>
    [Fact]
    public void ValidateGetPageField_WithScrollpathTargetRecOnly_ShouldSucceed()
    {
        // Build the GetPageField signature
        var functionInfo = new FunctionInfo
        {
            Name = "GetPageField",
            ReturnType = new TypeWithDimensionality(PeopleCodeType.Field),
            Parameters = new List<Parameter>
            {
                // [0] page: string
                new SingleParameter
                {
                    Name = "page",
                    ParameterType = new TypeWithDimensionality(PeopleCodeType.String)
                },

                // [1] scrollpath?: ((recname: @Record, row_num: number){0-2}, target_rec: @Record)
                new VariableParameter
                {
                    Name = "scrollpath",
                    MinCount = 0,
                    MaxCount = 1,
                    InnerParameter = new ParameterGroup
                    {
                        Name = "scrollpath",
                        Parameters = new List<Parameter>
                        {
                            // Inner repetition: (recname: @Record, row_num: number){0-2}
                            new VariableParameter
                            {
                                MinCount = 0,
                                MaxCount = 2,
                                InnerParameter = new ParameterGroup
                                {
                                    Parameters = new List<Parameter>
                                    {
                                        new ReferenceParameter(PeopleCodeType.Record)
                                        {
                                            Name = "recname"
                                        },
                                        new SingleParameter
                                        {
                                            Name = "row_num",
                                            ParameterType = new TypeWithDimensionality(PeopleCodeType.Number)
                                        }
                                    }
                                }
                            },
                            // target_rec: @Record
                            new ReferenceParameter(PeopleCodeType.Record)
                            {
                                Name = "target_rec"
                            }
                        }
                    }
                },

                // [2] target_row?: number
                new VariableParameter
                {
                    Name = "target_row",
                    MinCount = 0,
                    MaxCount = 1,
                    InnerParameter = new SingleParameter
                    {
                        ParameterType = new TypeWithDimensionality(PeopleCodeType.Number)
                    }
                },

                // [3] fieldname: string
                new SingleParameter
                {
                    Name = "fieldname",
                    ParameterType = new TypeWithDimensionality(PeopleCodeType.String)
                }
            }
        };

        // Test case: string, @RECORD, number, string
        // This should match:
        // - page = string
        // - scrollpath: {0-2} takes 0 iterations, target_rec takes @RECORD
        // - target_row = number
        // - fieldname = string
        var argumentTypes = new TypeInfo[]
        {
            TypeInfo.FromPeopleCodeType(PeopleCodeType.String),
            new ReferenceTypeInfo(PeopleCodeType.Record, "test", "test"),
            TypeInfo.FromPeopleCodeType(PeopleCodeType.Number),
            TypeInfo.FromPeopleCodeType(PeopleCodeType.String)
        };

        var validator = new FunctionCallValidator(NullTypeMetadataResolver.Instance);
        var arguments = argumentTypes;
        var result = validator.Validate(functionInfo, arguments);

        // Assert: Should be valid
        Assert.True(result.IsValid, $"Validation failed: {result.GetDetailedError()}");
    }

    /// <summary>
    /// Tests GetPageField with 1 repetition of the scrollpath inner group
    /// Test case: string, @RECORD, number, @RECORD, number, string
    /// </summary>
    [Fact]
    public void ValidateGetPageField_WithOneScrollpathRepetition_ShouldSucceed()
    {
        var functionInfo = BuildGetPageFieldSignature();

        var argumentTypes = new TypeInfo[]
        {
            TypeInfo.FromPeopleCodeType(PeopleCodeType.String),
            new ReferenceTypeInfo(PeopleCodeType.Record, "test", "test"),
            TypeInfo.FromPeopleCodeType(PeopleCodeType.Number),
            new ReferenceTypeInfo(PeopleCodeType.Record, "test", "test"),
            TypeInfo.FromPeopleCodeType(PeopleCodeType.Number),
            TypeInfo.FromPeopleCodeType(PeopleCodeType.String)
        };

        var validator = new FunctionCallValidator(NullTypeMetadataResolver.Instance);
        var arguments = argumentTypes;
        var result = validator.Validate(functionInfo, arguments);

        Assert.True(result.IsValid, $"Validation failed: {result.GetDetailedError()}");
    }

    /// <summary>
    /// Tests GetPageField with 2 repetitions of the scrollpath inner group
    /// Test case: string, @RECORD, number, @RECORD, number, @RECORD, number, string
    /// </summary>
    [Fact]
    public void ValidateGetPageField_WithTwoScrollpathRepetitions_ShouldSucceed()
    {
        var functionInfo = BuildGetPageFieldSignature();

        var argumentTypes = new TypeInfo[]
        {
            TypeInfo.FromPeopleCodeType(PeopleCodeType.String),
            new ReferenceTypeInfo(PeopleCodeType.Record, "test", "test"),
            TypeInfo.FromPeopleCodeType(PeopleCodeType.Number),
            new ReferenceTypeInfo(PeopleCodeType.Record, "test", "test"),
            TypeInfo.FromPeopleCodeType(PeopleCodeType.Number),
            new ReferenceTypeInfo(PeopleCodeType.Record, "test", "test"),
            TypeInfo.FromPeopleCodeType(PeopleCodeType.Number),
            TypeInfo.FromPeopleCodeType(PeopleCodeType.String)
        };

        var validator = new FunctionCallValidator(NullTypeMetadataResolver.Instance);
        var arguments = argumentTypes;
        var result = validator.Validate(functionInfo, arguments);

        Assert.True(result.IsValid, $"Validation failed: {result.GetDetailedError()}");
    }

    /// <summary>
    /// Tests GetPageField with scrollpath omitted entirely
    /// Test case: string, string
    /// </summary>
    [Fact]
    public void ValidateGetPageField_WithoutScrollpath_ShouldSucceed()
    {
        var functionInfo = BuildGetPageFieldSignature();

        var argumentTypes = new TypeInfo[]
        {
            TypeInfo.FromPeopleCodeType(PeopleCodeType.String),
            TypeInfo.FromPeopleCodeType(PeopleCodeType.String)
        };

        var validator = new FunctionCallValidator(NullTypeMetadataResolver.Instance);
        var arguments = argumentTypes;
        var result = validator.Validate(functionInfo, arguments);

        Assert.True(result.IsValid, $"Validation failed: {result.GetDetailedError()}");
    }

    /// <summary>
    /// Tests GetPageField with scrollpath but without target_row
    /// Test case: string, @RECORD, string
    /// </summary>
    [Fact]
    public void ValidateGetPageField_WithScrollpathWithoutTargetRow_ShouldSucceed()
    {
        var functionInfo = BuildGetPageFieldSignature();

        var argumentTypes = new TypeInfo[]
        {
            TypeInfo.FromPeopleCodeType(PeopleCodeType.String),
            new ReferenceTypeInfo(PeopleCodeType.Record, "test", "test"),
            TypeInfo.FromPeopleCodeType(PeopleCodeType.String)
        };

        var validator = new FunctionCallValidator(NullTypeMetadataResolver.Instance);
        var arguments = argumentTypes;
        var result = validator.Validate(functionInfo, arguments);

        Assert.True(result.IsValid, $"Validation failed: {result.GetDetailedError()}");
    }

    private static FunctionInfo BuildGetPageFieldSignature()
    {
        return new FunctionInfo
        {
            Name = "GetPageField",
            ReturnType = new TypeWithDimensionality(PeopleCodeType.Field),
            Parameters = new List<Parameter>
            {
                new SingleParameter
                {
                    Name = "page",
                    ParameterType = new TypeWithDimensionality(PeopleCodeType.String)
                },
                new VariableParameter
                {
                    Name = "scrollpath",
                    MinCount = 0,
                    MaxCount = 1,
                    InnerParameter = new ParameterGroup
                    {
                        Name = "scrollpath",
                        Parameters = new List<Parameter>
                        {
                            new VariableParameter
                            {
                                MinCount = 0,
                                MaxCount = 2,
                                InnerParameter = new ParameterGroup
                                {
                                    Parameters = new List<Parameter>
                                    {
                                        new ReferenceParameter(PeopleCodeType.Record)
                                        {
                                            Name = "recname"
                                        },
                                        new SingleParameter
                                        {
                                            Name = "row_num",
                                            ParameterType = new TypeWithDimensionality(PeopleCodeType.Number)
                                        }
                                    }
                                }
                            },
                            new ReferenceParameter(PeopleCodeType.Record)
                            {
                                Name = "target_rec"
                            }
                        }
                    }
                },
                new VariableParameter
                {
                    Name = "target_row",
                    MinCount = 0,
                    MaxCount = 1,
                    InnerParameter = new SingleParameter
                    {
                        ParameterType = new TypeWithDimensionality(PeopleCodeType.Number)
                    }
                },
                new SingleParameter
                {
                    Name = "fieldname",
                    ParameterType = new TypeWithDimensionality(PeopleCodeType.String)
                }
            }
        };
    }

    /// <summary>
    /// Tests backtracking for FetchValue signature where scrollpath is a required ParameterGroup
    /// containing a variable parameter.
    ///
    /// Signature: FetchValue(scrollpath: ((recname: @Record|field, row_num: number){0-2}, target_rec_or_field: @Record|field), target_row: number, fieldname: field|string?) -> any
    ///
    /// Test case: @RECORD, number, field
    /// Expected: Valid - the {0-2} should match 0 times, target_rec_or_field should consume @RECORD,
    ///           target_row should consume number, fieldname should consume field
    /// </summary>
    [Fact]
    public void ValidateFetchValue_WithZeroScrollpathRepetitions_ShouldSucceed()
    {
        var functionInfo = BuildFetchValueSignature();

        var argumentTypes = new TypeInfo[]
        {
            new ReferenceTypeInfo(PeopleCodeType.Record, "test", "test"),
            TypeInfo.FromPeopleCodeType(PeopleCodeType.Number),
            TypeInfo.FromPeopleCodeType(PeopleCodeType.Field)
        };

        var arguments = argumentTypes;
        var validator = new FunctionCallValidator(NullTypeMetadataResolver.Instance);
        var result = validator.Validate(functionInfo, arguments);

        Assert.True(result.IsValid, $"Validation failed: {result.GetDetailedError()}");
    }

    /// <summary>
    /// Tests FetchValue with 1 repetition of the scrollpath inner group
    /// Test case: @RECORD, number, @RECORD, number, field
    /// </summary>
    [Fact]
    public void ValidateFetchValue_WithOneScrollpathRepetition_ShouldSucceed()
    {
        var functionInfo = BuildFetchValueSignature();

        var argumentTypes = new TypeInfo[]
        {
            new ReferenceTypeInfo(PeopleCodeType.Record, "test", "test"),
            TypeInfo.FromPeopleCodeType(PeopleCodeType.Number),
            new ReferenceTypeInfo(PeopleCodeType.Record, "test", "test"),
            TypeInfo.FromPeopleCodeType(PeopleCodeType.Number),
            TypeInfo.FromPeopleCodeType(PeopleCodeType.Field)
        };

        var arguments = argumentTypes;
        var validator = new FunctionCallValidator(NullTypeMetadataResolver.Instance);
        var result = validator.Validate(functionInfo, arguments);

        Assert.True(result.IsValid, $"Validation failed: {result.GetDetailedError()}");
    }

    /// <summary>
    /// Tests FetchValue with 2 repetitions of the scrollpath inner group
    /// Test case: @RECORD, number, @RECORD, number, @RECORD, number, field
    /// </summary>
    [Fact]
    public void ValidateFetchValue_WithTwoScrollpathRepetitions_ShouldSucceed()
    {
        var functionInfo = BuildFetchValueSignature();

        var argumentTypes = new TypeInfo[]
        {
            new ReferenceTypeInfo(PeopleCodeType.Record, "test", "test"),
            TypeInfo.FromPeopleCodeType(PeopleCodeType.Number),
            new ReferenceTypeInfo(PeopleCodeType.Record, "test", "test"),
            TypeInfo.FromPeopleCodeType(PeopleCodeType.Number),
            new ReferenceTypeInfo(PeopleCodeType.Record, "test", "test"),
            TypeInfo.FromPeopleCodeType(PeopleCodeType.Number),
            TypeInfo.FromPeopleCodeType(PeopleCodeType.Field)
        };

        var arguments = argumentTypes;
        var validator = new FunctionCallValidator(NullTypeMetadataResolver.Instance);
        var result = validator.Validate(functionInfo, arguments);

        Assert.True(result.IsValid, $"Validation failed: {result.GetDetailedError()}");
    }

    /// <summary>
    /// Tests FetchValue with field type for recname (testing the union @Record|field)
    /// Test case: field, number, @RECORD, number, field
    /// </summary>
    [Fact]
    public void ValidateFetchValue_WithFieldInScrollpath_ShouldSucceed()
    {
        var functionInfo = BuildFetchValueSignature();

        var argumentTypes = new TypeInfo[]
        {
            TypeInfo.FromPeopleCodeType(PeopleCodeType.Field),  // recname can be field
            TypeInfo.FromPeopleCodeType(PeopleCodeType.Number),
            new ReferenceTypeInfo(PeopleCodeType.Record, "test", "test"),
            TypeInfo.FromPeopleCodeType(PeopleCodeType.Number),
            TypeInfo.FromPeopleCodeType(PeopleCodeType.Field)
        };

        var arguments = argumentTypes;
        var validator = new FunctionCallValidator(NullTypeMetadataResolver.Instance);
        var result = validator.Validate(functionInfo, arguments);

        Assert.True(result.IsValid, $"Validation failed: {result.GetDetailedError()}");
    }

    private static FunctionInfo BuildFetchValueSignature()
    {
        return new FunctionInfo
        {
            Name = "FetchValue",
            ReturnType = new TypeWithDimensionality(PeopleCodeType.Any),
            Parameters = new List<Parameter>
            {
                // scrollpath is a REQUIRED ParameterGroup (not wrapped in VariableParameter like GetPageField)
                new ParameterGroup
                {
                    Name = "scrollpath",
                    Parameters = new List<Parameter>
                    {
                        // Variable parameter: (recname: @Record|field, row_num: number){0-2}
                        new VariableParameter
                        {
                            MinCount = 0,
                            MaxCount = 2,
                            InnerParameter = new ParameterGroup
                            {
                                Parameters = new List<Parameter>
                                {
                                    new UnionParameter
                                    {
                                        Name = "recname",
                                        AllowedTypes = new List<TypeWithDimensionality>
                                        {
                                            new TypeWithDimensionality(PeopleCodeType.Record, isReference: true),
                                            TypeWithDimensionality.CreateBuiltIn(PeopleCodeType.Field)
                                        }
                                    },
                                    new SingleParameter
                                    {
                                        Name = "row_num",
                                        ParameterType = new TypeWithDimensionality(PeopleCodeType.Number)
                                    }
                                }
                            }
                        },
                        // target_rec_or_field: @Record|field (required within the group)
                        new UnionParameter
                        {
                            Name = "target_rec_or_field",
                            AllowedTypes = new List<TypeWithDimensionality>
                            {
                                new TypeWithDimensionality(PeopleCodeType.Record, isReference: true),
                                TypeWithDimensionality.CreateBuiltIn(PeopleCodeType.Field)
                            }
                        }
                    }
                },
                // target_row: number (REQUIRED - not optional)
                new SingleParameter
                {
                    Name = "target_row",
                    ParameterType = new TypeWithDimensionality(PeopleCodeType.Number)
                },
                // fieldname: field|string? (OPTIONAL)
                new VariableParameter
                {
                    Name = "fieldname",
                    MinCount = 0,
                    MaxCount = 1,
                    InnerParameter = new UnionParameter
                    {
                        AllowedTypes = new List<TypeWithDimensionality>
                        {
                            TypeWithDimensionality.CreateBuiltIn(PeopleCodeType.Field),
                            TypeWithDimensionality.CreateBuiltIn(PeopleCodeType.String)
                        }
                    }
                }
            }
        };
    }

    /// <summary>
    /// Tests that passing 'object' to an AppClass parameter issues a warning.
    /// Should pass validation but generate ImplicitNarrowingToAppClass warning.
    /// </summary>
    [Fact]
    public void ValidateObjectToAppClass_ShouldPassWithWarning()
    {
        // Create a function that accepts an AppClass parameter
        var functionInfo = new FunctionInfo
        {
            Name = "acceptVisitor",
            ReturnType = new TypeWithDimensionality(PeopleCodeType.Void),
            Parameters = new List<Parameter>
            {
                new SingleParameter
                {
                    Name = "oVisitor",
                    ParameterType = new TypeWithDimensionality(
                        PeopleCodeType.AppClass,
                        0,
                        "AUC_TREE:AbstractVisitor")
                }
            }
        };

        // Pass an 'object' type argument
        var argumentTypes = new TypeInfo[]
        {
            ObjectTypeInfo.Instance
        };

        var validator = new FunctionCallValidator(NullTypeMetadataResolver.Instance);
        var arguments = argumentTypes;
        var result = validator.Validate(functionInfo, arguments);

        // Should be valid
        Assert.True(result.IsValid, $"Validation should pass but failed: {result.GetDetailedError()}");

        // Should have exactly one warning
        Assert.Single(result.Warnings);

        // Check warning details
        var warning = result.Warnings[0];
        Assert.Equal(TypeWarningKind.ImplicitNarrowingToAppClass, warning.Kind);
        Assert.Equal(0, warning.ArgumentIndex);
        Assert.Equal("AUC_TREE:AbstractVisitor", warning.ExpectedType);
        Assert.Equal("object", warning.FoundType);
        Assert.Equal("acceptVisitor", warning.FunctionName);

        // Check default message contains useful info
        var message = warning.GetDefaultMessage();
        Assert.Contains("object", message);
        Assert.Contains("AUC_TREE:AbstractVisitor", message);
        Assert.Contains("cast", message);
    }

    /// <summary>
    /// Tests that passing 'any' to an AppClass parameter issues a warning.
    /// Should pass validation but generate ImplicitNarrowingToAppClass warning.
    /// </summary>
    [Fact]
    public void ValidateAnyToAppClass_ShouldPassWithWarning()
    {
        // Create a function that accepts an AppClass parameter
        var functionInfo = new FunctionInfo
        {
            Name = "processNode",
            ReturnType = new TypeWithDimensionality(PeopleCodeType.Void),
            Parameters = new List<Parameter>
            {
                new SingleParameter
                {
                    Name = "node",
                    ParameterType = new TypeWithDimensionality(
                        PeopleCodeType.AppClass,
                        0,
                        "MyPackage:TreeNode")
                }
            }
        };

        // Pass an 'any' type argument
        var argumentTypes = new TypeInfo[]
        {
            AnyTypeInfo.Instance
        };

        var validator = new FunctionCallValidator(NullTypeMetadataResolver.Instance);
        var arguments = argumentTypes;
        var result = validator.Validate(functionInfo, arguments);

        // Should be valid
        Assert.True(result.IsValid, $"Validation should pass but failed: {result.GetDetailedError()}");

        // Should have exactly one warning
        Assert.Single(result.Warnings);

        // Check warning details
        var warning = result.Warnings[0];
        Assert.Equal(TypeWarningKind.ImplicitNarrowingToAppClass, warning.Kind);
        Assert.Equal(0, warning.ArgumentIndex);
        Assert.Equal("MyPackage:TreeNode", warning.ExpectedType);
        Assert.Equal("any", warning.FoundType);
        Assert.Equal("processNode", warning.FunctionName);
    }

    /// <summary>
    /// Tests that passing a matching AppClass type does NOT generate a warning.
    /// </summary>
    [Fact]
    public void ValidateMatchingAppClass_ShouldPassWithoutWarning()
    {
        var functionInfo = new FunctionInfo
        {
            Name = "acceptVisitor",
            ReturnType = new TypeWithDimensionality(PeopleCodeType.Void),
            Parameters = new List<Parameter>
            {
                new SingleParameter
                {
                    Name = "oVisitor",
                    ParameterType = new TypeWithDimensionality(
                        PeopleCodeType.AppClass,
                        0,
                        "AUC_TREE:AbstractVisitor")
                }
            }
        };

        // Pass a matching AppClass type
        var argumentTypes = new TypeInfo[]
        {
            new AppClassTypeInfo("AUC_TREE:AbstractVisitor")
        };

        var validator = new FunctionCallValidator(NullTypeMetadataResolver.Instance);
        var arguments = argumentTypes;
        var result = validator.Validate(functionInfo, arguments);

        // Should be valid
        Assert.True(result.IsValid);

        // Should have NO warnings
        Assert.Empty(result.Warnings);
    }

    /// <summary>
    /// Tests that passing object to multiple AppClass parameters generates multiple warnings.
    /// </summary>
    [Fact]
    public void ValidateMultipleObjectToAppClass_ShouldGenerateMultipleWarnings()
    {
        var functionInfo = new FunctionInfo
        {
            Name = "compareNodes",
            ReturnType = new TypeWithDimensionality(PeopleCodeType.Boolean),
            Parameters = new List<Parameter>
            {
                new SingleParameter
                {
                    Name = "node1",
                    ParameterType = new TypeWithDimensionality(
                        PeopleCodeType.AppClass,
                        0,
                        "TreeNode")
                },
                new SingleParameter
                {
                    Name = "node2",
                    ParameterType = new TypeWithDimensionality(
                        PeopleCodeType.AppClass,
                        0,
                        "TreeNode")
                }
            }
        };

        // Pass two 'any' arguments
        var argumentTypes = new TypeInfo[]
        {
            AnyTypeInfo.Instance,
            AnyTypeInfo.Instance
        };

        var validator = new FunctionCallValidator(NullTypeMetadataResolver.Instance);
        var arguments = argumentTypes;
        var result = validator.Validate(functionInfo, arguments);

        // Should be valid
        Assert.True(result.IsValid);

        // Should have TWO warnings
        Assert.Equal(2, result.Warnings.Count);

        // Check first warning
        Assert.Equal(0, result.Warnings[0].ArgumentIndex);
        Assert.Equal("TreeNode", result.Warnings[0].ExpectedType);

        // Check second warning
        Assert.Equal(1, result.Warnings[1].ArgumentIndex);
        Assert.Equal("TreeNode", result.Warnings[1].ExpectedType);
    }

    /// <summary>
    /// Tests that $element polymorphic parameter type is resolved correctly
    /// when the object type is an array of strings.
    /// Signature: Find(value: $element) -> number
    /// Test case: Called on array of string with string argument
    /// Expected: Valid - $element should resolve to string
    /// </summary>
    [Fact]
    public void ValidateArrayFind_WithElementParameter_ShouldResolveToStringType()
    {
        // Build the Find signature with $element parameter
        var functionInfo = new FunctionInfo
        {
            Name = "Find",
            ReturnType = new TypeWithDimensionality(PeopleCodeType.Number),
            Parameters = new List<Parameter>
            {
                new SingleParameter
                {
                    Name = "value",
                    ParameterType = new TypeWithDimensionality(PeopleCodeType.ElementOfObject)
                }
            }
        };

        // Test case: array of string as object type, string argument
        var arrayOfString = new ArrayTypeInfo(1, PrimitiveTypeInfo.String);
        var argumentTypes = new TypeInfo[]
        {
            PrimitiveTypeInfo.String
        };

        var validator = new FunctionCallValidator(NullTypeMetadataResolver.Instance);
        var result = validator.Validate(functionInfo, argumentTypes, arrayOfString);

        // Assert: Should be valid - $element resolves to string when objectType is array of string
        Assert.True(result.IsValid, $"Validation failed: {result.GetDetailedError()}");
    }

    /// <summary>
    /// Tests that $element polymorphic parameter type fails validation
    /// when passed the wrong element type.
    /// Signature: Find(value: $element) -> number
    /// Test case: Called on array of string with number argument
    /// Expected: Invalid - $element should resolve to string, but number was provided
    /// </summary>
    [Fact]
    public void ValidateArrayFind_WithWrongElementType_ShouldFail()
    {
        // Build the Find signature with $element parameter
        var functionInfo = new FunctionInfo
        {
            Name = "Find",
            ReturnType = new TypeWithDimensionality(PeopleCodeType.Number),
            Parameters = new List<Parameter>
            {
                new SingleParameter
                {
                    Name = "value",
                    ParameterType = new TypeWithDimensionality(PeopleCodeType.ElementOfObject)
                }
            }
        };

        // Test case: array of string as object type, number argument (wrong!)
        var arrayOfString = new ArrayTypeInfo(1, PrimitiveTypeInfo.String);
        var argumentTypes = new TypeInfo[]
        {
            PrimitiveTypeInfo.Number
        };

        var validator = new FunctionCallValidator(NullTypeMetadataResolver.Instance);
        var result = validator.Validate(functionInfo, argumentTypes, arrayOfString);

        // Assert: Should fail - $element resolves to string, but number was provided
        Assert.False(result.IsValid);
        Assert.Equal(FunctionCallValidator.FailureKind.TypeMismatch, result.FailureKind);
        Assert.Equal(0, result.FailedAtArgumentIndex);
    }

    /// <summary>
    /// Find on a multi-dimensional array takes a scalar: a 2-D Find returns the first subarray
    /// whose first element equals the value (PeopleBooks).
    /// Signature: Find(value: $element) -> number
    /// Test case: Called on 2D array of number with a number, then with a 1D array of number
    /// Expected: the number is valid, the array is not
    /// </summary>
    [Fact]
    public void ValidateArrayFind_WithMultiDimensionalArray_TakesScalar()
    {
        // Build the Find signature with $element parameter
        var functionInfo = new FunctionInfo
        {
            Name = "Find",
            ReturnType = new TypeWithDimensionality(PeopleCodeType.Number),
            Parameters = new List<Parameter>
            {
                new SingleParameter
                {
                    Name = "value",
                    ParameterType = new TypeWithDimensionality(PeopleCodeType.ElementOfObject)
                }
            }
        };

        // Test case: 2D array of number as object type, 1D array of number argument
        var arrayOfArrayOfNumber = new ArrayTypeInfo(2, PrimitiveTypeInfo.Number);
        var arrayOfNumber = new ArrayTypeInfo(1, PrimitiveTypeInfo.Number);
        var argumentTypes = new TypeInfo[]
        {
            arrayOfNumber
        };

        var validator = new FunctionCallValidator(NullTypeMetadataResolver.Instance);

        var scalar = validator.Validate(functionInfo, new TypeInfo[] { PrimitiveTypeInfo.Number }, arrayOfArrayOfNumber);
        Assert.True(scalar.IsValid, $"Validation failed: {scalar.GetDetailedError()}");

        var row = validator.Validate(functionInfo, argumentTypes, arrayOfArrayOfNumber);
        Assert.False(row.IsValid);
    }

    /// <summary>
    /// A repeated parameter followed by a repeated group must backtrack to the split that uses
    /// every argument. SortScroll(level, @RECORD+, (any, order: string)+) with @(...) references
    /// (@ANY fits both the record and the sort-field slot): the first split that matches a prefix
    /// (two records, four sort pairs, one argument left over) used to end the search.
    /// </summary>
    [Fact]
    public void Repeated_parameter_backtracks_to_the_split_that_uses_every_argument()
    {
        var functionInfo = new FunctionInfo
        {
            Name = "SortScroll",
            ReturnType = new TypeWithDimensionality(PeopleCodeType.Boolean),
            Parameters = new List<Parameter>
            {
                new SingleParameter { Name = "level", ParameterType = new TypeWithDimensionality(PeopleCodeType.Number) },
                new VariableParameter
                {
                    Name = "scrollpath", MinCount = 1, MaxCount = int.MaxValue,
                    InnerParameter = new ReferenceParameter(PeopleCodeType.Record)
                },
                new VariableParameter
                {
                    Name = "sort_fields", MinCount = 1, MaxCount = int.MaxValue,
                    InnerParameter = new ParameterGroup
                    {
                        Parameters = new List<Parameter>
                        {
                            new SingleParameter { Name = "field", ParameterType = new TypeWithDimensionality(PeopleCodeType.Any) },
                            new SingleParameter { Name = "order", ParameterType = new TypeWithDimensionality(PeopleCodeType.String) }
                        }
                    }
                }
            }
        };

        var anyRef = new ReferenceTypeInfo(PeopleCodeType.Any, "", "");
        var arguments = new List<TypeInfo> { PrimitiveTypeInfo.Number, anyRef };
        for (int i = 0; i < 5; i++)
        {
            arguments.Add(anyRef);
            arguments.Add(PrimitiveTypeInfo.String);
        }

        var validator = new FunctionCallValidator(NullTypeMetadataResolver.Instance);
        var result = validator.Validate(functionInfo, arguments.ToArray());

        Assert.True(result.IsValid, $"Validation failed: {result.GetDetailedError()}");

        // No split fits a call without sort fields; the lenient pass still reports it
        var noSortFields = validator.Validate(functionInfo, new TypeInfo[] { PrimitiveTypeInfo.Number, anyRef });
        Assert.False(noSortFields.IsValid);
    }

    /// <summary>
    /// Tests that variable parameters generate numbered parameter names (1-indexed).
    /// Signature: Function(value: string{0-3}) -> void
    /// Test case: 3 string arguments
    /// Expected: Valid - parameter names should be "value1", "value2", "value3"
    /// </summary>
    [Fact]
    public void VariableParameter_GeneratesNumberedParameterNames()
    {
        // Arrange
        var variable = new VariableParameter
        {
            Name = "value",
            MinCount = 0,
            MaxCount = 3,
            InnerParameter = new SingleParameter
            {
                Name = "",
                ParameterType = new TypeWithDimensionality(PeopleCodeType.String)
            }
        };
        var parameters = new List<Parameter> { variable };
        var arguments = new TypeInfo[]
        {
            PrimitiveTypeInfo.String,
            PrimitiveTypeInfo.String,
            PrimitiveTypeInfo.String
        };

        var validator = new FunctionCallValidator(NullTypeMetadataResolver.Instance);

        // Act
        var result = validator.Validate(parameters, arguments);

        // Assert
        Assert.True(result.IsValid, $"Validation failed: {result.GetDetailedError()}");
        Assert.NotNull(result.ArgumentMappings);
        Assert.Equal(3, result.ArgumentMappings.Count);
        Assert.Equal("value1", result.ArgumentMappings[0].ParameterName);
        Assert.Equal("value2", result.ArgumentMappings[1].ParameterName);
        Assert.Equal("value3", result.ArgumentMappings[2].ParameterName);
    }

    /// <summary>
    /// Tests that variable parameters with minimum count generate numbered names correctly.
    /// Signature: Function(item: number{2-5}) -> void
    /// Test case: 4 number arguments
    /// Expected: Valid - parameter names should be "item1", "item2", "item3", "item4"
    /// </summary>
    [Fact]
    public void VariableParameter_WithMinimumCount_GeneratesNumberedNames()
    {
        // Arrange
        var variable = new VariableParameter
        {
            Name = "item",
            MinCount = 2,
            MaxCount = 5,
            InnerParameter = new SingleParameter
            {
                Name = "",
                ParameterType = new TypeWithDimensionality(PeopleCodeType.Number)
            }
        };
        var parameters = new List<Parameter> { variable };
        var arguments = new TypeInfo[]
        {
            PrimitiveTypeInfo.Number,
            PrimitiveTypeInfo.Number,
            PrimitiveTypeInfo.Number,
            PrimitiveTypeInfo.Number
        };

        var validator = new FunctionCallValidator(NullTypeMetadataResolver.Instance);

        // Act
        var result = validator.Validate(parameters, arguments);

        // Assert
        Assert.True(result.IsValid, $"Validation failed: {result.GetDetailedError()}");
        Assert.NotNull(result.ArgumentMappings);
        Assert.Equal(4, result.ArgumentMappings.Count);
        Assert.Equal("item1", result.ArgumentMappings[0].ParameterName);
        Assert.Equal("item2", result.ArgumentMappings[1].ParameterName);
        Assert.Equal("item3", result.ArgumentMappings[2].ParameterName);
        Assert.Equal("item4", result.ArgumentMappings[3].ParameterName);
    }

    /// <summary>
    /// Tests that variable parameters without names don't generate numbered names.
    /// Signature: Function(string{0-3}) -> void
    /// Test case: 2 string arguments
    /// Expected: Valid - parameter names should be empty (falls back to "arg{index}" in display)
    /// </summary>
    [Fact]
    public void VariableParameter_WithoutName_FallsBackToArgIndex()
    {
        // Arrange - variable parameter with empty name
        var variable = new VariableParameter
        {
            Name = "",  // No name set
            MinCount = 0,
            MaxCount = 3,
            InnerParameter = new SingleParameter
            {
                Name = "",
                ParameterType = new TypeWithDimensionality(PeopleCodeType.String)
            }
        };
        var parameters = new List<Parameter> { variable };
        var arguments = new TypeInfo[]
        {
            PrimitiveTypeInfo.String,
            PrimitiveTypeInfo.String
        };

        var validator = new FunctionCallValidator(NullTypeMetadataResolver.Instance);

        // Act
        var result = validator.Validate(parameters, arguments);

        // Assert
        Assert.True(result.IsValid, $"Validation failed: {result.GetDetailedError()}");
        Assert.NotNull(result.ArgumentMappings);
        Assert.Equal(2, result.ArgumentMappings.Count);
        // When no name is set, ParameterName should be empty
        // FunctionParameterNames styler will fall back to "arg{index}"
        Assert.Equal("", result.ArgumentMappings[0].ParameterName);
        Assert.Equal("", result.ArgumentMappings[1].ParameterName);
    }

    /// <summary>
    /// GetSQL / SQLExec style: first param is a union of reference and string
    /// (sqlname: @SQL|string). When the caller passes a SQL reference (SQL.FOO),
    /// MatchUnion must still record a mapping so inlay hints show "sqlname:".
    /// Regression: reference branch of MatchUnion used to return without RecordMapping.
    /// </summary>
    [Fact]
    public void UnionParameter_ReferenceAlternative_RecordsMappingName()
    {
        // Signature: GetSQL(sqlname: @SQL|string, paramlist: any*) -> SQL
        var sqlname = new UnionParameter(
            new[]
            {
                new TypeWithDimensionality(PeopleCodeType.SQL, isReference: true),
                new TypeWithDimensionality(PeopleCodeType.String)
            },
            name: "sqlname");

        var paramlist = new VariableParameter(
            new SingleParameter(PeopleCodeType.Any, name: ""),
            minCount: 0,
            maxCount: int.MaxValue,
            name: "paramlist");

        var parameters = new List<Parameter> { sqlname, paramlist };
        var arguments = new TypeInfo[]
        {
            new ReferenceTypeInfo(PeopleCodeType.SQL, "FOO", "SQL"),
            PrimitiveTypeInfo.String,
            PrimitiveTypeInfo.String
        };

        var validator = new FunctionCallValidator(NullTypeMetadataResolver.Instance);
        var result = validator.Validate(parameters, arguments);

        Assert.True(result.IsValid, $"Validation failed: {result.GetDetailedError()}");
        Assert.NotNull(result.ArgumentMappings);
        Assert.Equal(3, result.ArgumentMappings.Count);
        Assert.Equal("sqlname", result.ArgumentMappings[0].ParameterName);
        Assert.Equal("paramlist1", result.ArgumentMappings[1].ParameterName);
        Assert.Equal("paramlist2", result.ArgumentMappings[2].ParameterName);
    }

    /// <summary>
    /// Same GetSQL signature, but first arg is a string — the non-reference union
    /// branch already recorded mappings; keep it covered.
    /// </summary>
    [Fact]
    public void UnionParameter_StringAlternative_RecordsMappingName()
    {
        var sqlname = new UnionParameter(
            new[]
            {
                new TypeWithDimensionality(PeopleCodeType.SQL, isReference: true),
                new TypeWithDimensionality(PeopleCodeType.String)
            },
            name: "sqlname");

        var paramlist = new VariableParameter(
            new SingleParameter(PeopleCodeType.Any, name: ""),
            minCount: 0,
            maxCount: int.MaxValue,
            name: "paramlist");

        var parameters = new List<Parameter> { sqlname, paramlist };
        var arguments = new TypeInfo[]
        {
            PrimitiveTypeInfo.String,
            PrimitiveTypeInfo.String
        };

        var validator = new FunctionCallValidator(NullTypeMetadataResolver.Instance);
        var result = validator.Validate(parameters, arguments);

        Assert.True(result.IsValid, $"Validation failed: {result.GetDetailedError()}");
        Assert.NotNull(result.ArgumentMappings);
        Assert.Equal(2, result.ArgumentMappings.Count);
        Assert.Equal("sqlname", result.ArgumentMappings[0].ParameterName);
        Assert.Equal("paramlist1", result.ArgumentMappings[1].ParameterName);
    }
}
