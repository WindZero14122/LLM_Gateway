var
  LastReportedProgress: Integer;

procedure ReportInstallProgress(Current, Maximum: Integer);
var
  Target, Value: String;
  Percent: Integer;
begin
  if (Maximum <= 0) or (Current <= 0) or not WizardSilent then Exit;
  Target := GetEnv('LLMGATEWAY_SETUP_PROGRESS');
  if Target = '' then Exit;
  Percent := Int64(Current) * 100 div Maximum;
  if Percent > 100 then Percent := 100;
  if Percent <= LastReportedProgress then Exit;
  Value := IntToStr(Percent);
  while Length(Value) < 3 do Value := '0' + Value;
  if SaveStringToFile(Target, Value + #10, False) then LastReportedProgress := Percent;
end;
