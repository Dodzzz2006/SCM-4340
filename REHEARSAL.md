# بروفة Training

## ابدأ من نسخة معروفة

افتح PowerShell 7 في جذر المشروع. اتأكد إنك فاهم كل جزء تقدر تشرحه وتعدّله بنفسك. وضّح لفريق المادة إن Codex ساعد في كتابة الكود والاختبارات والتوثيق وشغّل الاختبارات، واتأكد من قواعد السماح بالمساعدة قبل التسليم.

```powershell
git log --oneline -6
. ./dev.ps1
dotnet restore Training.slnx -m:1 --locked-mode
dotnet build Training.slnx -m:1 --no-restore
dotnet Checks/bin/Debug/net10.0/Checks.dll baseline
```

كل case بيفتح A وB من الأول وبيقفلهم في الآخر. سيب ports 5211 لحد 5213 فاضية. الاختبار بيتابع نفس WebSocket وبيعمل GET وSOAP. ركّز على نفس transactionId طول أول 8 خطوات.

| الخطوة | REST | SOAP | WebSocket |
|---|---|---:|---|
| 1 | البداية | 4360 | ساكت |
| 2 | Team-A طلب 3 على 4340-R1، 201 | 4357 | Created |
| 3 | نفس الفريق والكورس، 409 | 4357 | ساكت |
| 4 | Administrator عدّل لـ5، 200 | 4355 | Updated |
| 5 | حاول 6، 400 | 4355 | ساكت |
| 6 | User حاول DELETE، 403 | 4355 | ساكت |
| 7 | Administrator لغى، 200 | 4360 | Cancelled |
| 8 | لغى تاني، 404 | 4360 | ساكت |

بعد الإلغاء GET بيرجع 404، ونفس الفريق يقدر يحجز تاني بـ ID جديد. نفس الفريق على كورس مختلف مسموح. معنى ساكت إننا مستنيين 300 ms ومفيش رسالة. ده اختبار بوقت محدد.

## اشرح رحلة حجز واحدة

1. افتح assignment-config.json. رقم التكليف 4340 وأول سعة 4360. آخر رقم في Student ID هو اللي اختار Training. فصلنا المسؤوليات عشان كل Service يبقى ليها مالك بيانات واضح وتشتغل لوحدها. تكلفة الفصل إن الاتصال ممكن يقطع.
2. افتح Enrolments/Program.cs وtoken.ps1. الـ JWT بيتوقّع بـ HS256 بمفتاح وقت التشغيل. بنتحقق من signature وissuer وaudience وexpiry قبل REST والـ WebSocket upgrade. فشل الهوية 401. لو User معروف بس معندوش صلاحية PUT أو DELETE ياخد 403.
3. افتح Enrolments/Register.cs عند Handle. POST بياخد JSON، بيعمل UUID وبيمنع التكرار تحت SemaphoreSlim. PUT بياخد seats بس وبيستبعد نفس الـ ID من فحص التكرار. افتح Shared/Rules.cs عشان توريهم مصدر الحد.
4. افتح contracts/capacity.proto وبعدين Capacity/Program.cs عند Apply. A بتسأل B عن السعة وبتبعت Reserve عن طريق typed gRPC على HTTP/2. B بس بتملك الرصيد. الحجز 3 بيخلّي المتاح 4357. تعديل 3 لـ5 بيخصم الفرق 2. الإلغاء بيرجّع 5 مرة واحدة.
5. افتح Enrolments/Feed.cs. بعد تأكيد B بنسجّل الحجز في A ونبعت Created للمشترك في نفس الكورس. افتح Enrolments/Soap.cs وclients/get.xml. طلب SOAP 1.1 مستقل بيسأل B عن طريق gRPC وبيشوف 4357. SOAP مش خطوة تلقائية في POST.
6. شغّل أوامر الأعطال تحت. انقطاع الاتصال قبل الكتابة بيرجع 503. لو الرد ضاع بعد الكتابة فالنتيجة مجهولة. Reconcile بيكرر نفس operationId عشان B ترجع نفس النتيجة. لو Service فقدت الذاكرة لازم reset للاتنين. مفيش ضمان لاسترجاع الحالة بعد crash.

```powershell
dotnet Checks/bin/Debug/net10.0/Checks.dll security
dotnet Checks/bin/Debug/net10.0/Checks.dll small
dotnet Checks/bin/Debug/net10.0/Checks.dll outage
```

للعرض اليدوي اتبع Local client session في README. افتح نافذة للـ servers ونافذة watch وسيبها مفتوحة. شغّل ./clients/rest.ps1 من النافذة اللي فيها المفتاح. اضغط Enter في نافذة الـ servers وأعد تشغيلها قبل تجربة منفصلة.

## تعديل مباشر قدام المعيد

1. افتح assignment-config.json وChecks/Program.cs عند case "boundary". اتأكد إن git diff HEAD -- assignment-config.json فاضي.
2. غيّر maximumSeats بس من 5 لـ4 واعمل Save. شغّل الأمر ده. الـ fixture بيقرأ الملف من جذر المشروع ويبعت نسخة مؤقتة للخدمتين، فمش محتاج build للتجربة دي.

```powershell
dotnet Checks/bin/Debug/net10.0/Checks.dll boundary
```

المفروض 4 تنجح والمتاح 4356، و5 تترفض في POST وPUT. الاختبار بيحسب الحد والعدد اللي بعده من الملف. بص على الأرقام في PASS بنفسك.

3. رجّع maximumSeats لـ5 واعمل Save وشغّل التالي.

```powershell
dotnet Checks/bin/Debug/net10.0/Checks.dll boundary
git diff --exit-code HEAD -- assignment-config.json
(Get-Content assignment-config.json -Raw | ConvertFrom-Json).maximumSeats
```

اتأكد إن 5 نجحت والمتاح 4355، و6 اترفضت، ومفيش diff وآخر رقم 5. لو هتستخدم السيرفرات العادية بعد تغيير الملف اعمل build جديد وأعد تشغيل الاتنين.

## النشر

افتح Capacity/Dockerfile وEnrolments/Dockerfile. كل image فيها برنامج واحد، وA بتوصل لـ B باسم capacity على شبكة خاصة. في k8s/app.yaml فيه Deployment واحد لكل خدمة وكل واحد replica واحدة. الـ ClusterIP بيدي عنوان داخلي والـ Secret بيتعمل وقت التشغيل. استخدم port-forward على loopback بس.

افتح pipeline.ps1. بيحدد Git SHA ويعمل restore وbuild ويشغّل الاختبارات. لو نجحت، بيبني images بالـ SHA ويختبرهم وبعدين بيحمّلهم في kind ويتأكد من الـ context والـ readiness. بيسجّل اسم الـ pod قبل وبعد الاستبدال وبيعمل reset للاتنين ويعيد smoke. شغّل ./pipeline.ps1 لما Docker وkind وkubectl يبقوا جاهزين. اعرض evidence/pipeline.log حسب نتيجته الفعلية. ما تقولش إن النشر نجح إلا بعد PASS full pipeline.

## التسليم

الـ repo لازم يبقى private باسم SCM-4340 وفريق المادة ياخد access. المطلوب رابط GitHub profile بس. الموعد الأصلي 17 ديسمبر 2026 عدى. اتأكد من فريق المادة من غير افتراض تمديد. العرض الفردي عليك.
